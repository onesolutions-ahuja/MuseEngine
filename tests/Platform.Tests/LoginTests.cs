using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 1 login tests (Phase 2). Two groups:
///   * No database needed: password hashing and the platform token.
///   * Database needed: the full two-step login against PostgreSQL,
///     reusing the Phase 1 test setup (admin connection, migrations,
///     a limited app role that cannot bypass RLS).
///
/// What the plan requires, and what is checked here:
///   * Step 1 answers the same for a known and an unknown email.
///   * A wrong password fails, with the same answer as an unknown email.
///   * A correct login returns a platform token carrying the right
///     tenant_id, and that token validates.
///   * A revoked token (logout) no longer validates.
///   * A token from one tenant cannot be used as another tenant's token:
///     the token carries its own tenant_id, and validation returns it.
/// </summary>
public sealed class LoginTests
{
    // -- Password hashing (no database) -------------------------------------

    [Fact]
    public void Password_Round_Trip()
    {
        var hash = PasswordHasher.Hash("correct-horse-battery");
        Assert.True(PasswordHasher.Verify("correct-horse-battery", hash));
        Assert.False(PasswordHasher.Verify("wrong-password", hash));
    }

    [Fact]
    public void Password_Too_Short_Is_Refused()
    {
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash("short"));
    }

    [Fact]
    public void Password_Bad_Hash_Format_Fails_Closed()
    {
        Assert.False(PasswordHasher.Verify("anything", "not-a-hash"));
        Assert.False(PasswordHasher.Verify("anything", "pbkdf2-sha256$abc$bad$bad"));
    }

    [Fact]
    public void Email_Normalization_Is_Case_Insensitive()
    {
        Assert.Equal("user@example.com", PasswordHasher.NormalizeEmail("  User@Example.COM "));
    }

    // -- Platform token (no database) ---------------------------------------

    private static PlatformTokenService TokenService() =>
        new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Token_Issue_And_Validate_Round_Trip()
    {
        var service = TokenService();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.Issue(tenantId, userId, TenantContext.PlatformAudience, TimeSpan.FromHours(4));
        var claims = service.Validate(token);

        Assert.NotNull(claims);
        Assert.Equal(tenantId, claims!.TenantId);
        Assert.Equal(userId, claims.UserId);
        Assert.Equal(TenantContext.PlatformAudience, claims.Audience);
        Assert.Equal(TimeSpan.FromHours(4), claims.ExpiresAt - claims.IssuedAt);
    }

    [Fact]
    public void Token_Tampered_Signature_Fails()
    {
        var service = TokenService();
        var token = service.Issue(Guid.NewGuid(), Guid.NewGuid(), TenantContext.PlatformAudience, TimeSpan.FromHours(4));

        // Change one character of the payload: the signature no longer matches.
        var tampered = token[..5] + (token[5] == 'A' ? 'B' : 'A') + token[6..];
        Assert.Null(service.Validate(tampered));
    }

    [Fact]
    public void Token_Wrong_Key_Fails()
    {
        var issuedByOneKey = TokenService().Issue(Guid.NewGuid(), Guid.NewGuid(), TenantContext.PlatformAudience, TimeSpan.FromHours(4));
        Assert.Null(TokenService().Validate(issuedByOneKey));
    }

    [Fact]
    public void Token_Expired_Fails()
    {
        var service = TokenService();
        var token = service.Issue(Guid.NewGuid(), Guid.NewGuid(), TenantContext.PlatformAudience, TimeSpan.FromSeconds(-1));
        Assert.Null(service.Validate(token));
    }

    [Fact]
    public void Token_Malformed_Fails()
    {
        var service = TokenService();
        Assert.Null(service.Validate(""));
        Assert.Null(service.Validate("not-a-token"));
        Assert.Null(service.Validate("a.b.c"));
    }

    // -- Revocation (no database) -------------------------------------------

    [Fact]
    public async Task Revoked_Token_Fails_Validation()
    {
        var service = TokenService();
        var store = new InMemoryTokenRevocationStore();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.Issue(tenantId, userId, TenantContext.PlatformAudience, TimeSpan.FromHours(4));
        var claims = service.Validate(token)!;

        Assert.False(await store.IsRevokedAsync(claims.TokenId));
        await store.RevokeAsync(claims.TokenId, claims.ExpiresAt);
        Assert.True(await store.IsRevokedAsync(claims.TokenId));
    }

    // -- Full login against PostgreSQL --------------------------------------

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

    private static string FindMigrationsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && directory is not null; i++)
        {
            var candidate = Path.Combine(directory.FullName, "db", "migrations");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not find db/migrations under the test run directory.");
    }

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException(
                "PostgreSQL is not reachable, so the database login tests cannot run. " +
                "Start PostgreSQL and set MUSEENGINE_TEST_CONNECTION_STRING to run them. " +
                $"Underlying error: {ex.Message}", ex);
        }
    }

    private static async Task PrepareDatabaseAsync(NpgsqlConnection admin)
    {
        await MigrationRunner.ApplyAsync(
            AdminConnectionString, FindMigrationsDirectory());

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
            GRANT SELECT, INSERT ON audit_log TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON users TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();
    }

    private sealed record SeededUser(Guid TenantId, Guid UserId, string Email);

    private static async Task<SeededUser> SeedUserAsync(
        NpgsqlConnection admin, string email, string password, string status = "active")
    {
        var tenantId = Guid.NewGuid();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Login Test Tenant " + tenantId);
            await tenant.ExecuteNonQueryAsync();
        }

        var userId = Guid.NewGuid();
        await using (var user = new NpgsqlCommand(
            """
            INSERT INTO users (tenant_id, id, email, password_hash, status)
            VALUES ($1, $2, $3, $4, $5)
            """,
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(userId);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash(password));
            user.Parameters.AddWithValue(status);
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            """
            INSERT INTO user_directory (email, tenant_id, user_id)
            VALUES ($1, $2, $3)
            """,
            admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(userId);
            await directory.ExecuteNonQueryAsync();
        }

        return new SeededUser(tenantId, userId, email);
    }

    private static ILoginService CreateLoginService()
    {
        var factory = new TenantConnectionFactory(AppConnectionString);
        var tokenService = new PlatformTokenService(RandomNumberGenerator.GetBytes(32));
        return new LoginService(
            factory,
            tokenService,
            new InMemoryTokenRevocationStore(),
            new AuditLogWriter());
    }

    private static async Task CleanupAsync(NpgsqlConnection admin, SeededUser user)
    {
        await using var deleteDirectory = new NpgsqlCommand(
            "DELETE FROM user_directory WHERE user_id = $1", admin);
        deleteDirectory.Parameters.AddWithValue(user.UserId);
        await deleteDirectory.ExecuteNonQueryAsync();

        await using var deleteUsers = new NpgsqlCommand(
            "DELETE FROM users WHERE id = $1", admin);
        deleteUsers.Parameters.AddWithValue(user.UserId);
        await deleteUsers.ExecuteNonQueryAsync();

        await using var deleteAudit = new NpgsqlCommand(
            "DELETE FROM audit_log WHERE tenant_id = $1", admin);
        deleteAudit.Parameters.AddWithValue(user.TenantId);
        await deleteAudit.ExecuteNonQueryAsync();

        await using var deleteTenant = new NpgsqlCommand(
            "DELETE FROM tenants WHERE id = $1", admin);
        deleteTenant.Parameters.AddWithValue(user.TenantId);
        await deleteTenant.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Step1_Same_Reply_For_Known_And_Unknown_Email()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "known@example.com", "correct-password-1");
        try
        {
            var service = CreateLoginService();
            var known = await service.GetSignInMethodsAsync("known@example.com");
            var unknown = await service.GetSignInMethodsAsync("nobody@example.com");
            var mixedCase = await service.GetSignInMethodsAsync("KNOWN@EXAMPLE.COM");

            Assert.Equal<string>(known, unknown);
            Assert.Equal<string>(known, mixedCase);
            Assert.Single(known);
            Assert.Equal("password", known[0]);
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }

    [Fact]
    public async Task Correct_Login_Returns_Token_With_Right_Tenant()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "alice@example.com", "correct-password-1");
        try
        {
            var service = CreateLoginService();
            var result = await service.AuthenticateAsync("alice@example.com", "correct-password-1");

            Assert.NotNull(result);
            Assert.Equal(user.TenantId, result!.TenantId);
            Assert.Equal(user.UserId, result.UserId);
            Assert.False(string.IsNullOrWhiteSpace(result.Token));

            var claims = await service.ValidateTokenAsync(result.Token);
            Assert.NotNull(claims);
            Assert.Equal(user.TenantId, claims!.TenantId);
            Assert.Equal(user.UserId, claims.UserId);
            Assert.Equal(TenantContext.PlatformAudience, claims.Audience);
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }

    [Fact]
    public async Task Wrong_Password_Fails_Like_Unknown_Email()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "bob@example.com", "correct-password-1");
        try
        {
            var service = CreateLoginService();

            Assert.Null(await service.AuthenticateAsync("bob@example.com", "wrong-password"));
            Assert.Null(await service.AuthenticateAsync("ghost@example.com", "correct-password-1"));
            Assert.Null(await service.AuthenticateAsync("BOB@EXAMPLE.COM", "wrong-password"));
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }

    [Fact]
    public async Task Disabled_User_Cannot_Log_In()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "carol@example.com", "correct-password-1", status: "disabled");
        try
        {
            var service = CreateLoginService();
            Assert.Null(await service.AuthenticateAsync("carol@example.com", "correct-password-1"));
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }

    [Fact]
    public async Task Revoked_Token_No_Longer_Validates()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "dave@example.com", "correct-password-1");
        try
        {
            var service = CreateLoginService();
            var result = await service.AuthenticateAsync("dave@example.com", "correct-password-1");
            Assert.NotNull(result);

            Assert.NotNull(await service.ValidateTokenAsync(result!.Token));
            Assert.True(await service.RevokeTokenAsync(result.Token));
            Assert.Null(await service.ValidateTokenAsync(result.Token));
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }

    [Fact]
    public async Task Login_Writes_An_Audit_Row_In_The_Right_Tenant()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);
        var user = await SeedUserAsync(admin, "erin@example.com", "correct-password-1");
        try
        {
            var service = CreateLoginService();
            var result = await service.AuthenticateAsync("erin@example.com", "correct-password-1");
            Assert.NotNull(result);

            await using var count = new NpgsqlCommand(
                "SELECT COUNT(*) FROM audit_log WHERE tenant_id = $1 AND action = 'user.login'",
                admin);
            count.Parameters.AddWithValue(user.TenantId);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            await CleanupAsync(admin, user);
        }
    }
}
