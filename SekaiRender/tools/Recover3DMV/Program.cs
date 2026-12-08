using System.Text;
using ReSekai;
using ReSekai.Decompiler.Input;
using ReSekai.Decompiler.Output;
using ReSekai.Decompiler.Pipeline;

Console.OutputEncoding = Encoding.UTF8;

string? projRoot = null;
string? extraTypesPath = null;
int jobs = Math.Max(1, Math.Min(8, Environment.ProcessorCount));
bool keepTemp = false;
bool onlyExtra = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--project" when i + 1 < args.Length:
            projRoot = Path.GetFullPath(args[++i]);
            break;
        case "--extra-types" when i + 1 < args.Length:
            extraTypesPath = Path.GetFullPath(args[++i]);
            break;
        case "--jobs" when i + 1 < args.Length && int.TryParse(args[++i], out int parsedJobs):
            jobs = Math.Max(1, parsedJobs);
            break;
        case "--keep-temp":
            keepTemp = true;
            break;
        case "--only-extra":
            onlyExtra = true;
            break;
        case "-h":
        case "--help":
            PrintUsage();
            return 0;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            PrintUsage();
            return 2;
    }
}

if (string.IsNullOrEmpty(projRoot))
{
    Console.Error.WriteLine("ERROR: --project <unity_project_dir> is required.");
    PrintUsage();
    return 2;
}

string work = Path.Join(projRoot, ".resekai");
string binary = Path.Join(work, "libil2cpp.so");
string metadata = Path.Join(work, "global-metadata.dat");
string factCache = Path.Join(work, "facts.cache");

if (!File.Exists(binary) || !File.Exists(metadata))
{
    Console.Error.WriteLine($"ERROR: Missing libil2cpp.so or global-metadata.dat in {work}");
    return 2;
}

string[] fullAssemblies =
[
    "Unity.RenderPipelines.Core.Runtime.dll",
    "Unity.RenderPipelines.Universal.Runtime.dll",
    "Unity.RenderPipeline.Universal.ShaderLibrary.dll",
    "Unity.Timeline.dll",
    "OverdrawForURP.dll",
    "sekai_timeline.Runtime.Common.dll",
    "Sekai.Character.V2.dll",
    "ThirdParty.SpringBone.dll",
    "FastLinq.dll",
    "CP.Common.Math.dll",
    "CP.Common.Logging.Core.dll",
];

string acsDir = Path.Join(projRoot, "Assets", "Scripts", "Assembly-CSharp");
if (!Directory.Exists(acsDir))
{
    Console.Error.WriteLine($"ERROR: Expected ReSekai stubs at {acsDir}");
    return 2;
}

var acsTypes = new SortedSet<string>(StringComparer.Ordinal);
if (!onlyExtra)
foreach (string file in Directory.EnumerateFiles(acsDir, "*.cs", SearchOption.AllDirectories))
{
    string rel = Path.GetRelativePath(acsDir, file).Replace('\\', '/');
    string dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
    string name = Path.GetFileNameWithoutExtension(file);
    string fullName = string.IsNullOrEmpty(dir) ? name : $"{dir.Replace('/', '.')}.{name}";
    if (fullName.StartsWith("MessagePack.", StringComparison.Ordinal)) continue;
    if (name.Contains("WorldBloom", StringComparison.Ordinal)) continue;

    bool selected =
        dir is "CP.Timeline" or "CP.Constraint" or "CP.Updatable" or "CPE.Live" or "Sekai.Core.Graphics" or "Sekai.Core.Rendering"
            or "Sekai.Rendering" or "Sekai.Scripts.Core.Common.Setup3D"
            or "Sekai.Core.Live.MaterialController"
            or "Sekai.Timeline.Common" or "Sekai.Timeline.Common.ControlGroupColorProcess"
            or "Sekai.Timeline.Common.ControlGroupFloatProcess" or "Sekai.Timeline.Common.ShaderProperty"
        || (dir == "Sekai.LivePerformance" && !name.Contains("CriAtom") && !name.Contains("SekaiAtom") && !name.Contains("SekaiMana") && !name.Contains("ManaMesh"))
        || (dir == "Sekai.Live.Model" && name.StartsWith("MusicVideo", StringComparison.Ordinal))
        || (dir == "Sekai.Core.Setup3DUtility" && name is "SetupLightUtility" or "SetupCameraUtility" or "CameraFactory" or "TimelineTrackNames")
        || (dir == "Sekai.Core.Live" && (
            name.EndsWith("Clip", StringComparison.Ordinal)
            || name.EndsWith("Track", StringComparison.Ordinal)
            || name.EndsWith("TrackAsset", StringComparison.Ordinal)
            || name.EndsWith("Behaviour", StringComparison.Ordinal)
            || name.EndsWith("ParamType", StringComparison.Ordinal)
            || name.EndsWith("Order", StringComparison.Ordinal)
            || name is "MusicVideoController" or "ObjectDisplayCameraLayerUtility"
                or "EffectDrawCameraSelectController" or "StageObjDrawCameraSelectController"
                or "CopyTransform" or "CharacterWindVolumeProvider" or "ParticleShaderSettings"
                or "WaterEyePreset" or "WaterEyePresetTable"))
        || (dir == "Sekai.Live" && name is
            "Background3DPlayer" or "CameraNode" or "CameraNodeBase" or "CharacterNode"
            or "CharacterModelParts" or "CharacterModelPartsGroup"
            or "LightNode" or "LiveEffectTimelineManager" or "ModelUtility"
            or "Penlight" or "PenlightAnimation" or "PenlightAnimationKey" or "PenlightColor"
            or "PenlightKey" or "PenlightNode" or "PenlightParameter"
            or "SekaiCharacterReflectionOffSettings" or "StageNode" or "TimelineNode"
            or "VolumeBehaviour" or "VolumeClip" or "VolumeMixerBehaviour" or "VolumeTrack")
        || name is "LiveEffectBehaviour" or "LiveEffectClip" or "LiveEffectMixerBehaviour" or "LiveEffectTrack"
            or "LiveLightFlare" or "CharacterModelInfo" or "LayerID" or "ShaderPropertyID" or "CameraDecoration"
            or "CameraAdjustment" or "CameraUtility" or "MainCamera" or "SubCamera" or "GraphicsUtility"
            or "CharacterModel" or "CharacterShadowController" or "CharacterAccessoryTransformController" or "CharacterAdjuster"
            or "MusicVideoData" or "CameraInfo" or "CharacterInfo" or "CutinInfo" or "MotionInfo"
            or "MusicItemInfo" or "MusicItemModel" or "PenlightInfo" or "PostEffectInfo" or "StageDecorationInfo" or "StageInfo"
            or "MeshFlareParaController" or "MeshFlareParaTexData" or "EnablePostEffectToCameraDecoration"
            or "LiveMonitor" or "LiveMonitorManager" or "LiveMonitorCache"
            or "BillboardView" or "HoldPosition" or "KeyboardAdjuster" or "LookAtAxis" or "MaterialST"
            or "ReflectionColorBlendShaderPropertyId"
            or "ShaderProperty" or "ShaderPropertyGroup" or "ShaderPropertyControlGroup" or "ShaderPropertyMetaControlGroup"
            or "SekaiCharacterAmbientLight" or "SekaiCharacterRimLight"
            or "SekaiGlobalCharacterShadowLight" or "SekaiGlobalSettings"
            or "SekaiAmbientLight" or "SekaiCharacterDirectionalLight" or "SekaiDirectionalLight"
            or "SekaiGlobalSpotLight" or "SekaiFlareLight" or "StageFactory"
            or "CharacterLightConstants" or "CharacterLightData"
            or "CharacterLoaderBase" or "CharacterLoaderSekai" or "GameObjectUtility";

    if (selected)
    {
        acsTypes.Add(fullName);
    }
}

if (string.IsNullOrEmpty(extraTypesPath) && !onlyExtra)
{
    string defaultExtra = Path.GetFullPath(Path.Join(projRoot, "..", "..", "tools", "recovery_extra_types.txt"));
    if (File.Exists(defaultExtra))
    {
        extraTypesPath = defaultExtra;
        Console.WriteLine($"Using default extra types list: {defaultExtra}");
    }
}

if (!string.IsNullOrEmpty(extraTypesPath))
{
    if (!File.Exists(extraTypesPath))
    {
        Console.Error.WriteLine($"ERROR: --extra-types file not found: {extraTypesPath}");
        return 2;
    }
    foreach (string line in File.ReadAllLines(extraTypesPath))
    {
        string trimmed = line.Trim();
        if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('#'))
            acsTypes.Add(trimmed);
    }
}

string acsTypesFile = Path.Join(work, "mv_acs_types.txt");
File.WriteAllLines(acsTypesFile, acsTypes);
Console.WriteLine($"Targeted Assembly-CSharp types: {acsTypes.Count}");

Console.WriteLine("=== Loading ProgramModel ===");
var model = ModelBuilder.Load(binary, metadata).Model;
var fieldNames = new SerializedFieldNames(model);

string stage1 = Path.Join(work, "stage_engine");
string stage2 = Path.Join(work, "stage_acs");
string stubsDir = Path.Join(work, "assemblies_stubs");
string srcOut1 = Path.Join(work, "src_engine");
string srcOut2 = Path.Join(work, "src_acs");

if (!Directory.Exists(stubsDir))
{
    Console.WriteLine("=== Writing skeleton stubs ===");
    new Skeleton(model).Write(stubsDir);
}

if (!onlyExtra)
{
    Console.WriteLine("=== Pass 1: Recovering engine/URP/Timeline/SpringBone/CharacterV2 assemblies ===");
    var res1 = RecoverySession.Run(new RecoveryRequest(binary, metadata, stage1)
    {
        Assemblies = fullAssemblies,
        SourceLayout = "project",
        NoSource = true,
        KeepGoing = true,
        Jobs = jobs,
        MethodTimeoutSeconds = 120,
        Options = new ReSekai.Decompiler.Options.RecoveryOptions { FactCacheFile = factCache },
    }, Console.WriteLine);
    Console.WriteLine($"Pass 1 DONE: selected={res1.SelectedMethods}, emitted={res1.EmittedMethods}, partial={res1.PartialMethods}, failed={res1.EmitFailures}");
}

Console.WriteLine("=== Pass 2: Recovering targeted Assembly-CSharp 3DMV/rendering types ===");
var res2 = RecoverySession.Run(new RecoveryRequest(binary, metadata, stage2)
{
    Types = acsTypesFile,
    SourceLayout = "project",
    NoSource = true,
    KeepGoing = true,
    Jobs = jobs,
    MethodTimeoutSeconds = 120,
    Options = new ReSekai.Decompiler.Options.RecoveryOptions { FactCacheFile = factCache },
}, Console.WriteLine);
Console.WriteLine($"Pass 2 DONE: selected={res2.SelectedMethods}, emitted={res2.EmittedMethods}, partial={res2.PartialMethods}, failed={res2.EmitFailures}");

if (Directory.Exists(srcOut1)) { try { Directory.Delete(srcOut1, true); } catch { } }
if (Directory.Exists(srcOut2)) { try { Directory.Delete(srcOut2, true); } catch { } }

if (!onlyExtra)
foreach (string asmFile in fullAssemblies)
{
    string asmPath = Path.Join(stage1, "assemblies", asmFile);
    if (!File.Exists(asmPath)) continue;
    Console.WriteLine($"Decompiling C# source for {asmFile}...");
    SourceProject.Write(asmPath, Path.Join(stage1, "assemblies"), srcOut1, _ => true,
        transforms: fieldNames, stubs: () => stubsDir, jobs: jobs);
    ApplyToUnity(asmFile, Path.Join(srcOut1, asmFile), asmPath, onlyExisting: false);
}

{
    string asmFile = "Assembly-CSharp.dll";
    string asmPath = Path.Join(stage2, "assemblies", asmFile);
    Console.WriteLine($"Decompiling targeted C# source for {asmFile}...");
    SourceProject.Write(asmPath, Path.Join(stage2, "assemblies"), srcOut2,
        t => acsTypes.Contains(t.FullName),
        transforms: fieldNames, stubs: () => stubsDir, jobs: jobs);
    ApplyToUnity(asmFile, Path.Join(srcOut2, asmFile), asmPath, onlyExisting: false, onlySelected: acsTypes);
}

if (!keepTemp)
{
    foreach (string d in new[] { stage1, stage2, srcOut1, srcOut2, stubsDir })
    {
        if (Directory.Exists(d))
        {
            try { Directory.Delete(d, true); }
            catch (Exception ex) { Console.WriteLine($"[warn] Could not remove temp dir {d}: {ex.Message}"); }
        }
    }
}

Console.WriteLine("ALL RECOVERED AND APPLIED!");
return 0;

void PrintUsage()
{
    Console.WriteLine("Usage: Recover3DMV --project <unity_project_dir> [--extra-types <extra_types.txt>] [--jobs <N>] [--keep-temp]");
}

void ApplyToUnity(string asmFile, string srcDir, string dllPath, bool onlyExisting, ISet<string>? onlySelected = null)
{
    string asmName = Path.GetFileNameWithoutExtension(asmFile);
    string targetRoot = Path.Join(projRoot!, "Assets", "Scripts", Output.Safe(asmName));
    int written = 0;
    foreach (string file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
    {
        string relative = Path.GetRelativePath(srcDir, file).Replace('\\', '/');
        if (relative.StartsWith("references/", StringComparison.Ordinal)
            || relative == "Properties/StrippedAttributes.cs"
            || relative == "Properties/AssemblyInfo.cs"
            || relative == "Properties/AwaiterExtensions.cs")
            continue;

        string safe = string.Join('/', relative.Split('/').Select(part =>
            new[] { ".framework", ".bundle", ".plugin", ".androidlib" }.Any(s => part.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                ? part.Replace('.', '_') : part));
        string dest = Path.Join(targetRoot, safe.Replace('/', Path.DirectorySeparatorChar));
        bool isNativeMath = relative == NativeMathSource.Path;
        if (onlyExisting && !File.Exists(dest) && !isNativeMath) continue;
        if (onlySelected is not null && !isNativeMath)
        {
            string dir = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? "";
            string name = Path.GetFileNameWithoutExtension(relative);
            string fullName = string.IsNullOrEmpty(dir) ? name : $"{dir.Replace('/', '.')}.{name}";
            bool matched = onlySelected.Contains(fullName)
                || onlySelected.Any(s => s.StartsWith(fullName + "`", StringComparison.Ordinal));
            if (!matched) continue;
        }
        string code = File.ReadAllText(file);
        if (asmName == "Unity.RenderPipelines.Core.Runtime" && relative == "UnityEngine.Rendering/CoreUtils.cs")
            code = GeneratedSource.EditorRenderCleanup(code);
        if (isNativeMath)
            code = NativeMathSource.ForUnity(code, dllPath);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, code, new UTF8Encoding(false));
        string metaPath = dest + ".meta";
        if (!File.Exists(metaPath))
        {
            string guid = Output.Guid("source:" + asmName + "/" + relative);
            File.WriteAllText(metaPath,
                $"fileFormatVersion: 2\nguid: {guid}\nMonoImporter:\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n",
                new UTF8Encoding(false));
        }
        written++;
    }
    Console.WriteLine($"Applied {written} files -> Assets/Scripts/{Output.Safe(asmName)}");
}
