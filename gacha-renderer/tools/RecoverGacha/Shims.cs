using System.Security.Cryptography;
using System.Text;
using ReSekai.Decompiler.Model;

namespace ReSekai;

static class CriWareSdk { public const string Windows = "UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN"; }

static class Output
{
    public static string Guid(string identity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];

    public static string Safe(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string safe = new(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        safe = safe.Trim().Trim('.').TrimEnd('~');
        if (safe.Length == 0) return "_";
        if (System.Text.RegularExpressions.Regex.IsMatch(
                safe.Split('.')[0],
                @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            safe = "_" + safe;
        return safe.Length > 80 ? safe[..64] + "_" + Guid(text)[..8] : safe;
    }
}

static class AttrExt
{
    public static bool HasAttribute(this IReadOnlyList<CustomAttributeDef> attrs, string fullName)
        => attrs.Any(a => a.Constructor.Owner.FullName == fullName);
}
