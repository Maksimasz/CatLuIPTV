using System.Security.Cryptography;

namespace IptvPlayer;

public sealed record ProtectedChannel(string Name, string StreamKey);

public sealed class ParentalControlSettings
{
    private const int Iterations = 150_000;
    public bool Enabled { get; set; }
    public string? PinSalt { get; set; }
    public string? PinHash { get; set; }
    public List<string> Groups { get; set; } = [];
    public List<ProtectedChannel> Channels { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPin => !string.IsNullOrWhiteSpace(PinSalt) && !string.IsNullOrWhiteSpace(PinHash);

    public static bool IsValidPin(string pin) => pin.Length is >= 4 and <= 8 && pin.All(char.IsAsciiDigit);

    public void SetPin(string pin)
    {
        if (!IsValidPin(pin)) throw new ArgumentException(nameof(pin));
        var salt = RandomNumberGenerator.GetBytes(16);
        PinSalt = Convert.ToBase64String(salt);
        PinHash = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, 32));
    }

    public bool VerifyPin(string pin)
    {
        if (!HasPin || !IsValidPin(pin)) return false;
        try
        {
            var salt = Convert.FromBase64String(PinSalt!);
            var expected = Convert.FromBase64String(PinHash!);
            return salt.Length == 16 && expected.Length == 32 &&
                CryptographicOperations.FixedTimeEquals(expected,
                    Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, 32));
        }
        catch (FormatException) { return false; }
    }

    public bool IsBlocked(string name, string group, string streamKey) => Enabled &&
        (Groups.Any(item => Same(item, group)) ||
         Channels.Any(item => item is not null && (Same(item.Name, name) || item.StreamKey == streamKey)));

    public static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
