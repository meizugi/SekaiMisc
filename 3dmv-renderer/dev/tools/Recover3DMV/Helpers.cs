using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ReSekai.Decompiler.Model;

namespace ReSekai;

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
        if (Regex.IsMatch(safe.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase))
            safe = "_" + safe;
        return safe.Length > 80 ? safe[..64] + "_" + Guid(text)[..8] : safe;
    }
}

static class ScriptLayoutExtensions
{
    public static bool HasAttribute(this IReadOnlyList<CustomAttributeDef> attributes, string name) =>
        attributes.Any(a => a.Constructor.Owner.FullName == name);
}

static class GeneratedSource
{
    public static string EditorRenderCleanup(string source)
    {
        source = source.ReplaceLineEndings("\n");
        var rx = new Regex(
            @"(?m)^(\t\tpublic static void Destroy\(global::UnityEngine.Object obj\)\n\t\t\{\n\t\t\tif \(obj != null\)\n\t\t\t\{\n)(\t\t\t\tglobal::UnityEngine.Object.Destroy\(obj\);)$");
        return rx.Replace(source, match => match.Groups[1].Value + """
        #if UNITY_EDITOR
                        if (!global::UnityEngine.Application.isPlaying)
                        {
                            global::UnityEngine.Object.DestroyImmediate(obj);
                            return;
                        }
        #endif

        """ + match.Groups[2].Value, 1);
    }
}
