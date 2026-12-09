using System.Security.Cryptography;

namespace Platform.Modules.Identity;

/// <summary>
/// Password hashing for Module 1 login. PBKDF2-SHA256, built into .NET —
/// no extra package, no shortcut. A plain password is never stored and
/// never logged. The stored string carries its own parameters, so the
/// iteration count can be raised later without re-hashing every user
/// at once (a login can re-hash when it verifies an old format).
///
/// Format: <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;base64 salt&gt;$&lt;base64 hash&gt;</c>
/// </summary>
public static class PasswordHasher
{
    public const int MinimumLength = 8;
    public const int DefaultIterations = 210_000;

    /// <summary>
    /// A valid-format hash of a random password. Login verifies a wrong
    /// password against this when the email does not exist, so an unknown
    /// email takes about the same time as a wrong password and no timing
    /// difference leaks whether the email exists.
    /// </summary>
    public static readonly string DummyHash = Hash("dummy-password-that-is-never-a-real-password-7f3a");

    public static string Hash(string password, int iterations = DefaultIterations)
    {
        if (password is null)
        {
            throw new ArgumentNullException(nameof(password));
        }

        if (password.Length < MinimumLength)
        {
            throw new ArgumentException(
                $"Password must be at least {MinimumLength} characters long.",
                nameof(password));
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            outputLength: 32);

        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"pbkdf2-sha256${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public static bool Verify(string password, string storedHash)
    {
        if (password is null || storedHash is null)
        {
            return false;
        }

        var parts = storedHash.Split('$');
        if (parts.Length != 4
            || parts[0] != "pbkdf2-sha256"
            || !int.TryParse(
                parts[1],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var iterations)
            || iterations <= 0)
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expectedHash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var actualHash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            outputLength: expectedHash.Length);

        // Fixed-time comparison: a wrong password must not leak how many
        // bytes matched.
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>One email belongs to one tenant: the lookup key is the email, lower-cased and trimmed.</summary>
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
}
