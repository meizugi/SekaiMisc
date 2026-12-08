using System.Reflection;
using System.Text;
using ReSekai;
using ReSekai.Decompiler.Input;
using ReSekai.Decompiler.Model;

Console.OutputEncoding = Encoding.UTF8;

string? projRoot = null;
string? bundlesDir = null;
string? apkPath = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--project" when i + 1 < args.Length:
            projRoot = Path.GetFullPath(args[++i]);
            break;
        case "--bundles" when i + 1 < args.Length:
            bundlesDir = Path.GetFullPath(args[++i]);
            break;
        case "--apk" when i + 1 < args.Length:
            apkPath = Path.GetFullPath(args[++i]);
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

if (string.IsNullOrEmpty(projRoot) || string.IsNullOrEmpty(bundlesDir) || string.IsNullOrEmpty(apkPath))
{
    Console.Error.WriteLine("Usage: SyncBundles --project <unity_project> --apk <merged.apk> --bundles <staging_bundles_dir>");
    return 2;
}

string work = Path.Join(projRoot, ".resekai");
string binary = Path.Join(work, "libil2cpp.so");
string metadata = Path.Join(work, "global-metadata.dat");
if (!File.Exists(binary) || !File.Exists(metadata))
{
    Console.Error.WriteLine($"ERROR: Missing libil2cpp.so or global-metadata.dat in {work}");
    return 2;
}

string tempOut = Path.Join(work, "_sync_tmp");
if (Directory.Exists(tempOut))
{
    try { Directory.Delete(tempOut, true); } catch { }
}
Directory.CreateDirectory(tempOut);

Console.WriteLine("[SyncBundles] Loading ProgramModel...");
var model = ModelBuilder.Load(binary, metadata).Model;
var output = new Output(tempOut);
var packages = new Packages();
var fakeOpts = new Options(apkPath, tempOut, bundlesDir, Full: false, Upm: "auto", Extract: false);
await packages.Prepare(fakeOpts, model, output);

var scripts = new Scripts(model, packages, output);
// Populate script GUID targets in memory without regenerating any C# stub files!
var targetsField = typeof(Scripts).GetField("targets", BindingFlags.NonPublic | BindingFlags.Instance)!;
var targets = (Dictionary<string, string>)targetsField.GetValue(scripts)!;
foreach (var assembly in model.Assemblies)
{
    if (Scripts.Engine(assembly.AssemblyName) || packages.Assemblies.ContainsKey(assembly.AssemblyName))
        continue;
    foreach (var t in assembly.Types.Where(t => t.DeclaringType is null))
    {
        string relative = $"{(t.Namespace.Length == 0 ? "" : Output.Safe(t.Namespace) + "/")}{Output.Safe(t.SimpleName)}.cs";
        string guid = Output.Guid("source:" + assembly.AssemblyName + "/" + relative);
        targets[new ScriptName(assembly.AssemblyName, t.Namespace, t.Name).Key] = guid;
    }
}
Console.WriteLine($"[SyncBundles] Indexed {targets.Count} script GUIDs in memory.");

var project = new Project(output, scripts, new(model), packages);
using var apk = new Apk(apkPath);
var resources = new Resources(apk, bundlesDir);

Console.WriteLine($"[SyncBundles] Scanning {resources.Units.Count} resource units...");
foreach (var unit in resources.Units)
{
    project.Scan(resources.Open(unit));
}
project.PrepareTextures();
project.Animations.Prepare();
project.BindScripts();
Shader.Setup(output);

HashSet<string> exported = [];
int writtenUnits = 0;
foreach (var unit in resources.Units)
{
    // Skip exporting APK base assets (already in unity_project); only export staged bundles!
    if (unit.Name == "APK") continue;
    writtenUnits++;
    foreach (var file in resources.Open(unit))
    {
        if (!exported.Add(file.Name) || !project.Documents.TryGetValue(file.Name, out var documents)) continue;
        var objects = file.Objects.ToDictionary(i => i.Id);
        foreach (var document in documents)
        {
            try
            {
                if (document.Texture is not null) Textures.Write(document, resources, output);
                else if (document.Imported) Media.Write(file, objects[document.Main], document, project, resources, output);
                else
                {
                    Yaml yaml = new(pointer => project.Reference(file, document, pointer));
                    foreach (long id in document.Objects)
                    {
                        var item = objects[id];
                        Value value = Media.Inline(project.Read(file, item), resources);
                        if (file.Types[item.Type].ClassId == 91)
                        {
                            foreach (var converted in new Controllers(value, document, reason => output.Note("控制器", document.Path, reason, true)).Convert())
                                yaml.Document(converted.ClassId, converted.Id, converted.Value.Schema, converted.Value);
                            continue;
                        }
                        var editor = project.Editor(file, item, value);
                        yaml.Document(file.Types[item.Type].ClassId, document.FileId(id), editor.Schema, editor.Value, document.Settings);
                    }
                    output.Write(document.Path, yaml.ToString());
                    if (!document.Settings)
                        output.Meta(document.Path, document.Guid,
                            document.Prefab ? "PrefabImporter" : document.Scene ? "DefaultImporter" : "NativeFormatImporter",
                            document.Prefab || document.Scene ? "" : $"  mainObjectFileID: {document.FileId(document.Main)}\n",
                            document.Bundle);
                }
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or IOException or ArgumentException or OverflowException)
            {
                output.Note("资源写出", document.Path, error.Message, true);
            }
        }
    }
}
output.Finish();

// Merge exported bundle assets (including Assets/Objects where ReSekai writes Timeline TrackAssets!)
// without touching Assets/Scripts or custom viewer scripts.
int copied = 0;
foreach (string sub in new[] { "Assets/Sekai", "Assets/Objects", "Assets/Shader", "Assets/AssetBundle", "Assets/Resources" })
{
    string srcRoot = Path.Join(tempOut, sub.Replace('/', Path.DirectorySeparatorChar));
    if (!Directory.Exists(srcRoot)) continue;
    string dstRoot = Path.Join(projRoot, sub.Replace('/', Path.DirectorySeparatorChar));
    foreach (string srcFile in Directory.EnumerateFiles(srcRoot, "*", SearchOption.AllDirectories))
    {
        string rel = Path.GetRelativePath(srcRoot, srcFile);
        string dstFile = Path.Join(dstRoot, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
        File.Copy(srcFile, dstFile, overwrite: true);
        copied++;
    }
}
// Ensure folder .meta files under copied asset roots exist in destination
string srcAssets = Path.Join(tempOut, "Assets");
if (Directory.Exists(srcAssets))
{
    foreach (string meta in Directory.EnumerateFiles(srcAssets, "*.meta", SearchOption.AllDirectories))
    {
        string rel = Path.GetRelativePath(srcAssets, meta).Replace('\\', '/');
        if (!rel.StartsWith("Sekai/", StringComparison.OrdinalIgnoreCase)
            && !rel.StartsWith("Objects/", StringComparison.OrdinalIgnoreCase)
            && !rel.StartsWith("Shader/", StringComparison.OrdinalIgnoreCase)
            && !rel.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase))
            continue;
        string dstMeta = Path.Join(projRoot, "Assets", rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(dstMeta))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dstMeta)!);
            File.Copy(meta, dstMeta, overwrite: false);
        }
    }
}

try { Directory.Delete(tempOut, true); } catch { }
Console.WriteLine($"[SyncBundles] Synced {writtenUnits} bundle(s), copied {copied} file(s), errors={output.Errors}.");
return 0;

namespace ReSekai
{
    sealed record Options(string Apk, string Output, string? Resources, bool Full, string Upm, bool Extract);
}
