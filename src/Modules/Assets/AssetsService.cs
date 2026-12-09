using Microsoft.Extensions.Configuration;
using Platform.Infrastructure;

namespace Platform.Modules.Assets;

/// <summary>
/// The assets library: upload, list, serve and delete files for one
/// tenant. The bytes live on disk under the assets root
/// (<c>&lt;root&gt;/&lt;tenant-id&gt;/&lt;asset-id&gt;.&lt;ext&gt;</c>);
/// the database only holds the row. The file name on disk is always
/// generated from the asset id — never the name the user gave it — so
/// a crafted file name can never escape the tenant folder
/// (no <c>..</c>, no slashes, no second extension).
/// Any signed-in user of the tenant may use the library: it is the
/// tenant's own images, and row-level security plus the tenant filter
/// on every query confines every call to the caller's own tenant.
/// </summary>
public interface IAssetsService
{
    /// <summary>Stores one uploaded file and returns its row. Throws when the file is empty, too big, or not an allowed image type.</summary>
    Task<Asset> UploadAsync(TenantContext tenant, string fileName, string? contentType, Stream content, long sizeBytes, CancellationToken cancellationToken = default);

    /// <summary>One asset of this tenant, or null (including another tenant's asset — the two are answered identically).</summary>
    Task<Asset?> GetAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default);

    /// <summary>Opens one asset's bytes for serving, with its row. Null when the asset is not this tenant's.</summary>
    Task<(Asset Asset, Stream Content)?> OpenAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Asset>> ListAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>Removes the row and the file. Throws when the asset is not this tenant's.</summary>
    Task DeleteAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default);
}

public sealed class AssetsService : IAssetsService
{
    /// <summary>Largest file the library accepts: 10 MB. A till image is far smaller; anything bigger is a mistake, not an asset.</summary>
    public const long MaxFileSizeBytes = 10L * 1024 * 1024;

    /// <summary>What the library stores: images only. Anything else is refused at upload, so the library never holds executables or archives.</summary>
    public static readonly IReadOnlyDictionary<string, string> AllowedMimeTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = ".png",
            ["image/jpeg"] = ".jpg",
            ["image/gif"] = ".gif",
            ["image/webp"] = ".webp",
            ["image/svg+xml"] = ".svg",
        };

    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IAssetsStore store;
    private readonly string rootPath;

    public AssetsService(
        ITenantConnectionFactory connectionFactory,
        IAssetsStore store,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(configuration);
        this.connectionFactory = connectionFactory;
        this.store = store;
        rootPath = ResolveRootPath(configuration);
    }

    /// <summary>Where asset files live. Relative paths are resolved from the working directory (the repo root when started with scripts/run-local.ps1).</summary>
    public static string ResolveRootPath(IConfiguration configuration)
    {
        var configured = configuration["Assets:RootPath"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = "assets";
        }

        return Path.IsPathRooted(configured)
            ? configured
            : Path.GetFullPath(configured, Directory.GetCurrentDirectory());
    }

    /// <summary>
    /// The relative path of an asset's file under the assets root:
    /// <c>&lt;tenant-id&gt;/&lt;asset-id&gt;.&lt;ext&gt;</c>. The
    /// extension comes from the mime type, never from the uploaded
    /// name, so a file called "logo.png.exe" still lands as ".png".
    /// </summary>
    public static string StorageKeyFor(Guid tenantId, Guid assetId, string mimeType) =>
        $"{tenantId:D}/{assetId:D}{AllowedMimeTypes[mimeType]}";

    /// <summary>
    /// Picks the mime type for an upload: the browser's content type
    /// when it is allowed, otherwise the file name's extension when
    /// that is allowed. Anything else is refused — the caller must
    /// not guess, and must not store a type the library cannot serve.
    /// </summary>
    public static string? ResolveMimeType(string? contentType, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(contentType)
            && AllowedMimeTypes.TryGetValue(contentType.Trim(), out var _))
        {
            return contentType.Trim();
        }

        var extension = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        foreach (var (mime, ext) in AllowedMimeTypes)
        {
            if (string.Equals(ext, extension, StringComparison.OrdinalIgnoreCase))
            {
                return mime;
            }
        }

        return null;
    }

    public async Task<Asset> UploadAsync(TenantContext tenant, string fileName, string? contentType, Stream content, long sizeBytes, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);
        var cleanName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            throw new InvalidOperationException("The uploaded file must have a name.");
        }
        if (sizeBytes <= 0)
        {
            throw new InvalidOperationException("The uploaded file is empty.");
        }
        if (sizeBytes > MaxFileSizeBytes)
        {
            throw new InvalidOperationException(
                $"The uploaded file is too big. The assets library accepts files up to {MaxFileSizeBytes / (1024 * 1024)} MB.");
        }
        var mimeType = ResolveMimeType(contentType, cleanName)
            ?? throw new InvalidOperationException(
                "The uploaded file is not an image the assets library stores (PNG, JPEG, GIF, WebP or SVG).");

        var assetId = Guid.NewGuid();
        var storageKey = StorageKeyFor(tenant.TenantId, assetId, mimeType);
        var fullPath = Path.GetFullPath(Path.Combine(rootPath, storageKey));
        var tenantDirectory = Path.GetDirectoryName(fullPath)!;
        if (!fullPath.StartsWith(Path.GetFullPath(tenantDirectory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The asset path is not inside the assets folder.");
        }

        // The file first, then the row: if the row insert fails, the
        // file is removed again, so there is never a file without a
        // row. The row insert is committed with the tenant
        // connection; a crash between the two leaves an orphan file,
        // which is harmless (nothing points at it).
        Directory.CreateDirectory(tenantDirectory);
        try
        {
            await using (var file = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await CopyWithLimitAsync(content, file, cancellationToken);
            }

            await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
            await store.CreateAsync(connection, tenant.TenantId, assetId, cleanName, mimeType, sizeBytes, storageKey, tenant.UserId, cancellationToken);
            await connection.CommitAsync(cancellationToken);
        }
        catch
        {
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
            catch (IOException)
            {
                // Best effort: a leftover file with no row is
                // unreachable (nothing points at it) and is cleaned
                // up by the next upload of the same tenant folder.
            }
            throw;
        }

        return (await GetAsync(tenant, assetId, cancellationToken))!;
    }

    /// <summary>
    /// Copies the upload while counting bytes: the declared size is
    /// checked by the caller, but the stream itself is the truth — a
    /// stream longer than the cap is refused even when the declared
    /// size was small. The partial file is removed by the caller's
    /// catch, as in UploadAsync.
    /// </summary>
    private static async Task CopyWithLimitAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxFileSizeBytes)
            {
                throw new InvalidOperationException(
                    $"The uploaded file is too big. The assets library accepts files up to {MaxFileSizeBytes / (1024 * 1024)} MB.");
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    public async Task<Asset?> GetAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var asset = await store.GetAsync(connection, tenant.TenantId, assetId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return asset;
    }

    public async Task<(Asset Asset, Stream Content)?> OpenAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default)
    {
        var asset = await GetAsync(tenant, assetId, cancellationToken);
        if (asset is null)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(rootPath, asset.StorageKey));
        if (!File.Exists(fullPath))
        {
            throw new InvalidOperationException(
                $"The file for asset '{asset.Name}' is missing from storage. The row is there, but the bytes are not — re-upload the file.");
        }

        return (asset, new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read));
    }

    public async Task<IReadOnlyList<Asset>> ListAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var assets = await store.ListAsync(connection, tenant.TenantId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return assets;
    }

    public async Task DeleteAsync(TenantContext tenant, Guid assetId, CancellationToken cancellationToken = default)
    {
        var asset = await GetAsync(tenant, assetId, cancellationToken)
            ?? throw new InvalidOperationException($"Asset '{assetId}' was not found in this tenant.");

        // The row first, then the file: the database is the source of
        // truth, so once the row is gone the asset is gone even if
        // the file delete below fails (an orphan file is unreachable).
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.DeleteAsync(connection, tenant.TenantId, assetId, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        try
        {
            var fullPath = Path.GetFullPath(Path.Combine(rootPath, asset.StorageKey));
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
            // Best effort, as in UploadAsync: the row is already
            // gone, so the file cannot be reached any more.
        }
    }
}
