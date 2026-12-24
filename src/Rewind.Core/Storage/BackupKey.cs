using System.Security.Cryptography;
using System.Text;

namespace Rewind.Core.Storage;

/// <summary>The password is needed before this backup can be read or added to.</summary>
public sealed class LockedBackupException() : InvalidOperationException("This backup is encrypted. Enter its password to open it.");
public sealed class WrongPasswordException() : InvalidOperationException("That password or recovery key doesn't open this backup.");

/// <summary>The secret that encrypts one backup folder or file.</summary>
public sealed class BackupKey
{
    private const int NonceBytes = 12, TagBytes = 16;
    /// <summary>How much longer something gets when it is sealed.</summary>
    public const int Overhead = NonceBytes + TagBytes;

    private readonly byte[] _content;
    private readonly byte[] _names;

    public BackupKey(byte[] master)
    {
        if (master.Length != 32) throw new ArgumentException("A key has 32 bytes.", nameof(master));
        Master = master;
        _content = Derive("Rewind contents");
        _names = Derive("Rewind names");
    }

    internal byte[] Master { get; }

    public static BackupKey Random() => new(RandomNumberGenerator.GetBytes(32));

    private byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, Master, 32, info: Encoding.UTF8.GetBytes(purpose));

    /// <param name="label">What this is. It must be the same when opening, so one part can't be passed off as another.</param>
    public byte[] Seal(ReadOnlySpan<byte> plain, string label)
    {
        var sealedBytes = new byte[Overhead + plain.Length];
        var nonce = sealedBytes.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_content, TagBytes);
        aes.Encrypt(nonce, plain, sealedBytes.AsSpan(Overhead), sealedBytes.AsSpan(NonceBytes, TagBytes), Encoding.UTF8.GetBytes(label));
        return sealedBytes;
    }

    /// <summary>Null when it was changed, or belongs to another key or label.</summary>
    public byte[]? Open(ReadOnlySpan<byte> sealedBytes, string label)
    {
        if (sealedBytes.Length < Overhead) return null;
        var plain = new byte[sealedBytes.Length - Overhead];
        using var aes = new AesGcm(_content, TagBytes);
        try
        {
            aes.Decrypt(sealedBytes[..NonceBytes], sealedBytes[Overhead..], sealedBytes.Slice(NonceBytes, TagBytes), plain, Encoding.UTF8.GetBytes(label));
            return plain;
        }
        catch (AuthenticationTagMismatchException) { return null; }
    }

    /// <summary>
    /// The name a piece has on the drive. A plain SHA-256 name would show which known files are in the backup.
    /// Each half of a SHA-256 is already unique and random-looking, so encrypting the halves one by one gives nothing away.
    /// </summary>
    public string HideName(string hash)
    {
        using var aes = Names();
        return Convert.ToHexStringLower(aes.EncryptEcb(Convert.FromHexString(hash), PaddingMode.None));
    }

    public string RevealName(string name)
    {
        using var aes = Names();
        return Convert.ToHexStringLower(aes.DecryptEcb(Convert.FromHexString(name), PaddingMode.None));
    }

    private Aes Names()
    {
        var aes = Aes.Create();
        aes.Key = _names;
        return aes;
    }
}

/// <summary>A key for backups that don't exist yet. Made first, so the person has the recovery key before anything depends on it.</summary>
public sealed record NewKey(KeyInfo Info, BackupKey Key, string RecoveryKey)
{
    public static NewKey Make(string password)
    {
        var (info, key, recovery) = KeyInfo.Create(password);
        return new NewKey(info, key, recovery);
    }
}

/// <summary>What is stored openly beside an encrypted backup, so the password or recovery key can open it.</summary>
public sealed record KeyInfo(byte[] Salt, int Rounds, byte[] ByPassword, byte[] ByRecoveryKey, byte[] Check)
{
    public const int ShortestPassword = 8;
    private const int NormalRounds = 600_000, MostRounds = 10_000_000;
    private const string Letters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // No I, L, O or U, which are easy to misread.
    private const string ByPasswordLabel = "password", ByRecoveryLabel = "recovery key";

    public static (KeyInfo Info, BackupKey Key, string RecoveryKey) Create(string password)
    {
        if (password.Length < ShortestPassword) throw new InvalidOperationException($"Use a password with at least {ShortestPassword} characters.");
        var key = BackupKey.Random();
        var salt = RandomNumberGenerator.GetBytes(16);
        var recovery = string.Concat(RandomNumberGenerator.GetBytes(32).Select(value => Letters[value % 32]));
        var info = new KeyInfo(salt, NormalRounds,
            FromPassword(password, salt, NormalRounds).Seal(key.Master, ByPasswordLabel), FromRecoveryKey(recovery, salt).Seal(key.Master, ByRecoveryLabel), key.Seal([], "check"));
        return (info, key, string.Join('-', recovery.Chunk(4).Select(part => new string(part))));
    }

    /// <summary>Null when the text is neither the password nor the recovery key.</summary>
    public BackupKey? Unlock(string secret)
    {
        // The numbers come from the drive, so they aren't trusted to be sensible.
        if (Salt is not { Length: >= 8 and <= 64 } || Rounds is < 1000 or > MostRounds || ByPassword is null || ByRecoveryKey is null)
            throw new InvalidDataException("The backup's information file is damaged.");
        var master = FromPassword(secret, Salt, Rounds).Open(ByPassword, ByPasswordLabel);
        if (master is null && Tidy(secret) is { Length: 32 } recovery) master = FromRecoveryKey(recovery, Salt).Open(ByRecoveryKey, ByRecoveryLabel);
        return master is { Length: 32 } && new BackupKey(master) is var key && IsFor(key) ? key : null;
    }

    /// <summary>Whether a remembered key belongs to this backup. Somebody could have put their own backup in its place.</summary>
    public bool IsFor(BackupKey key) => Check is not null && key.Open(Check, "check") is not null;

    private static BackupKey FromPassword(string password, byte[] salt, int rounds) =>
        // The same letters can be typed in more than one way, such as an accent on its own.
        new(Rfc2898DeriveBytes.Pbkdf2(password.Normalize(NormalizationForm.FormC), salt, rounds, HashAlgorithmName.SHA512, 32));

    // It is random already, so it needs no slowing down.
    private static BackupKey FromRecoveryKey(string recovery, byte[] salt) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(recovery), 32, salt, Encoding.UTF8.GetBytes("Rewind recovery")));

    private static string Tidy(string text) => new([.. text.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)
        .Select(letter => letter switch { 'O' => '0', 'I' or 'L' => '1', _ => letter })]);
}
