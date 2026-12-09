using Microsoft.Extensions.Configuration;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Assets;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// The assets library against real PostgreSQL and a temporary folder
/// on disk: upload, list, serve and delete, the cross-tenant 404,
/// and the refusals (empty, too big, not an image). Needs PostgreSQL
/// running (same setup as DataResolverDbTests). The checks run as the
/// limited museengine_test_app role, never as a superuser.
/// </summary>
public sealed class AssetsDbTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";

    private static string AdminConnectionString =>
        Environment.GetEnvironmentVariable("MUSEENGINE_TEST_CONNECTION_STRING")
        ?? "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=<redacted>";

    private static string AppConnectionString
    {
        get
        {
            var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            {
                Username = AppRole,
                Password = AppRolePassword,
            };
            return builder.ConnectionString;
        }
    }

    private static readonly byte[] PngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG signature
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // IHDR, 1x1
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0x60, 0x00, 0x00, 0x00,
        0x02, 0x00, 0x01, 0xE2, 0x21, 0xBC, 0x33, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    ];

    private Guid tenantId;
    private Guid userId;
    private Guid otherTenantId;
    private Guid otherUserId;
    private string rootPath = "";
    private IAssetsService assetsService = null!;

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);
    private TenantContext OtherContext => new(otherTenantId, otherUserId, TenantContext.PlatformAudience);

    public async Task InitializeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await MigrationRunner.ApplyAsync(AdminConnectionString, FindMigrationsDirectory());

        await using var createRole = new NpgsqlCommand(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'museengine_test_app') THEN
                    CREATE ROLE museengine_test_app LOGIN PASSWORD 'museengine_test_app';
                END IF;
            END
            $$;
            GRANT USAGE ON SCHEMA public TO museengine_test_app;
            GRANT SELECT ON user_directory TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON assets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON users TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        otherTenantId = Guid.NewGuid();
        otherUserId = Guid.NewGuid();
        await CreateTenantUserAsync(admin, tenantId, userId, "assets-user@example.com", "Assets Test Tenant");
        await CreateTenantUserAsync(admin, otherTenantId, otherUserId, "assets-other@example.com", "Assets Other Tenant");

        rootPath = Path.Combine(Path.GetTempPath(), "museengine-assets-test-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Assets:RootPath"] = rootPath })
            .Build();
        assetsService = new AssetsService(
            new TenantConnectionFactory(AppConnectionString),
            new DbAssetsStore(),
            configuration);
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        foreach (var tenant in new[] { tenantId, otherTenantId })
        {
            await using var delete = new NpgsqlCommand(
                """
                DELETE FROM assets WHERE tenant_id = $1;
                DELETE FROM user_directory WHERE tenant_id = $1;
                DELETE FROM users WHERE tenant_id = $1;
                DELETE FROM tenants WHERE id = $1;
                """,
                admin);
            delete.Parameters.AddWithValue(tenant);
            await delete.ExecuteNonQueryAsync();
        }

        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    [Fact]
    public async Task Upload_List_Serve_Delete_RoundTrip()
    {
        var uploaded = await assetsService.UploadAsync(
            Context, "logo.png", "image/png", new MemoryStream(PngBytes), PngBytes.Length);

        Assert.Equal("logo.png", uploaded.Name);
        Assert.Equal("image/png", uploaded.MimeType);
        Assert.Equal(PngBytes.Length, uploaded.SizeBytes);
        Assert.StartsWith($"{tenantId:D}/", uploaded.StorageKey);
        Assert.True(File.Exists(Path.Combine(rootPath, uploaded.StorageKey)));

        var listed = await assetsService.ListAsync(Context);
        Assert.Single(listed);
        Assert.Equal(uploaded.Id, listed[0].Id);

        var opened = await assetsService.OpenAsync(Context, uploaded.Id);
        Assert.NotNull(opened);
        await using var content = opened!.Value.Content;
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory);
        Assert.Equal(PngBytes, memory.ToArray());
        Assert.Equal("image/png", opened.Value.Asset.MimeType);

        await assetsService.DeleteAsync(Context, uploaded.Id);
        Assert.Null(await assetsService.GetAsync(Context, uploaded.Id));
        Assert.Empty(await assetsService.ListAsync(Context));
        Assert.False(File.Exists(Path.Combine(rootPath, uploaded.StorageKey)));
    }

    [Fact]
    public async Task OtherTenantsAsset_IsNotVisible_AndCannotBeDeleted()
    {
        var uploaded = await assetsService.UploadAsync(
            Context, "logo.png", "image/png", new MemoryStream(PngBytes), PngBytes.Length);

        Assert.Null(await assetsService.GetAsync(OtherContext, uploaded.Id));
        Assert.Null(await assetsService.OpenAsync(OtherContext, uploaded.Id));
        Assert.Empty(await assetsService.ListAsync(OtherContext));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            assetsService.DeleteAsync(OtherContext, uploaded.Id));

        // Still there, in the owning tenant.
        Assert.NotNull(await assetsService.GetAsync(Context, uploaded.Id));
    }

    [Fact]
    public async Task Upload_EmptyFile_IsRefused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            assetsService.UploadAsync(Context, "empty.png", "image/png", new MemoryStream([]), 0));
    }

    [Fact]
    public async Task Upload_TooBigStream_IsRefused_EvenWhenDeclaredSmall()
    {
        var big = new byte[(int)AssetsService.MaxFileSizeBytes + 1];
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            assetsService.UploadAsync(Context, "big.png", "image/png", new MemoryStream(big), 100));
    }

    [Fact]
    public async Task Upload_UnsupportedType_IsRefused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            assetsService.UploadAsync(Context, "setup.exe", "application/octet-stream", new MemoryStream([1, 2, 3]), 3));
    }

    [Fact]
    public async Task Upload_HostileFileName_LandsUnderTenantFolder()
    {
        var uploaded = await assetsService.UploadAsync(
            Context, "../../evil.png", "image/png", new MemoryStream(PngBytes), PngBytes.Length);

        // The uploaded name is kept as the display name, but the file
        // on disk is the generated name under the tenant folder.
        Assert.Equal("evil.png", uploaded.Name);
        Assert.StartsWith($"{tenantId:D}/", uploaded.StorageKey);
        Assert.DoesNotContain("..", uploaded.StorageKey);
        Assert.True(File.Exists(Path.Combine(rootPath, uploaded.StorageKey)));
    }

    private async Task CreateTenantUserAsync(NpgsqlConnection admin, Guid tenant, Guid user, string email, string tenantName)
    {
        await using (var insertTenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            insertTenant.Parameters.AddWithValue(tenant);
            insertTenant.Parameters.AddWithValue(tenantName);
            await insertTenant.ExecuteNonQueryAsync();
        }

        await using (var userCommand = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            userCommand.Parameters.AddWithValue(tenant);
            userCommand.Parameters.AddWithValue(user);
            userCommand.Parameters.AddWithValue(email);
            userCommand.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await userCommand.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenant);
            directory.Parameters.AddWithValue(user);
            await directory.ExecuteNonQueryAsync();
        }
    }

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static string FindMigrationsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "db", "migrations");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not find db/migrations.");
    }
}
