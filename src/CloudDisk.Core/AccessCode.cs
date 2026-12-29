using System.Security.Cryptography;
using System.Text;

namespace CloudDisk.Core;

/// <summary>
/// Code XXXX-XXXX-XXXX : 4 caractères publics pour trouver le PC, puis 8 caractères secrets (40 bits).
/// </summary>
public sealed class AccessCode
{
    // Sans I, L, O ni U, faciles à confondre.
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    readonly byte[] _key;

    public string Text { get; }
    public string Locator => Text[..4];

    AccessCode(string raw)
    {
        Text = $"{raw[..4]}-{raw[4..8]}-{raw[8..]}";
        _key = Rfc2898DeriveBytes.Pbkdf2(raw[4..], Encoding.ASCII.GetBytes("CloudDisk-v1" + raw[..4]), 200_000, HashAlgorithmName.SHA256, 32);
    }

    public static AccessCode Generate() => new(RandomNumberGenerator.GetString(Alphabet, 12));

    /// <summary>Accepte minuscules, espaces et tirets, et corrige O→0, I/L→1. Null si le format est faux.</summary>
    public static AccessCode? Parse(string? text) => Normalize(text) is { Length: 12 } raw ? new(raw) : null;

    /// <summary>Caractères valides du texte, ou null s'il contient autre chose.</summary>
    public static string? Normalize(string? text)
    {
        var sb = new StringBuilder();
        foreach (var c in (text ?? "").ToUpperInvariant())
        {
            if (c == '-' || char.IsWhiteSpace(c)) continue;
            var fixedChar = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
            if (!Alphabet.Contains(fixedChar)) return null;
            sb.Append(fixedChar);
        }
        return sb.ToString();
    }

    /// <summary>Preuve de connaissance du code, liée aux deux certificats : un intermédiaire ne peut pas la relayer.</summary>
    public byte[] Proof(string role, string hostNonce, string clientNonce, string hostFingerprint, string clientFingerprint) =>
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(string.Join('|', "CloudDisk-v1", role, hostNonce, clientNonce, hostFingerprint, clientFingerprint)));

    public static string NewNonce() => RandomNumberGenerator.GetHexString(64);
}