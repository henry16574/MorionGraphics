<#
.SYNOPSIS
    Generates docs\api-data.js from compiled Release assemblies and XML docs across all 25 Morion Graphics NuGet packages.
.DESCRIPTION
    Compiles and runs a temporary pure-.NET 10 BCL reflection tool (no external NuGet packages required)
    to extract every public type, member, signature, inheritance chain, and UTF-8 XML <summary> comment
    across all 25 library assemblies in MorionGraphics.sln.
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$OutputPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$docsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $docsDir
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $docsDir "api-data.js"
}

$packages = @(
    "Morion.Graphics",
    "Morion.Graphics.Codecs.Av1",
    "Morion.Graphics.Codecs.Avc",
    "Morion.Graphics.Codecs.Hevc",
    "Morion.Graphics.Codecs.Jxl",
    "Morion.Graphics.Codecs.Dng",
    "Morion.Graphics.Codecs.Psd",
    "Morion.Graphics.Codecs.Tiff",
    "Morion.Graphics.Codecs.Exr",
    "Morion.Graphics.Codecs.Jp2",
    "Morion.Graphics.Photo",
    "Morion.Graphics.Capture",
    "Morion.Graphics.Lottie",
    "Morion.Graphics.Documents",
    "Morion.Graphics.Video",
    "Morion.Graphics.Hardware",
    "Morion.Graphics.Hardware.Cuda",
    "Morion.Graphics.Views.Native",
    "Morion.Graphics.Views.WindowsDesktop",
    "Morion.Graphics.Views.Avalonia",
    "Morion.Graphics.Views.Maui",
    "Morion.Graphics.Views.Unity",
    "Morion.Graphics.Charts",
    "Morion.Graphics.Charts.Native",
    "Morion.Graphics.Charts.WindowsDesktop"
)

function Resolve-PackageArtifact {
    param(
        [string]$SrcRoot,
        [string]$PkgName,
        [string]$Config
    )
    $binConfig = Join-Path $SrcRoot (Join-Path $PkgName (Join-Path "bin" $Config))
    if (-not (Test-Path $binConfig)) {
        throw "Missing build output directory for ${PkgName}: $binConfig"
    }

    # Prefer net10.0 / net10.0-windows directly under bin\<Config> (avoid RID subdirs like linux-x64)
    $candidates = @(
        (Join-Path $binConfig (Join-Path "net10.0" "$PkgName.dll")),
        (Join-Path $binConfig (Join-Path "net10.0-windows" "$PkgName.dll"))
    )

    $dllPath = $null
    foreach ($c in $candidates) {
        if (Test-Path $c) {
            $dllPath = $c
            break
        }
    }

    if (-not $dllPath) {
        $found = Get-ChildItem -Path $binConfig -Filter "$PkgName.dll" -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notlike "*linux-*" -and $_.FullName -notlike "*osx-*" } |
            Select-Object -First 1
        if ($found) {
            $dllPath = $found.FullName
        }
    }

    if (-not $dllPath) {
        throw "Could not locate compiled assembly $PkgName.dll under $binConfig. Build $PkgName in $Config first."
    }

    $xmlPath = [System.IO.Path]::ChangeExtension($dllPath, ".xml")
    if (-not (Test-Path $xmlPath)) {
        Write-Warning "XML documentation file not found for ${PkgName}: $xmlPath"
        $xmlPath = ""
    }

    return [PSCustomObject]@{
        Package = $PkgName
        Dll     = $dllPath
        Xml     = $xmlPath
    }
}

$srcRoot = Join-Path $repoRoot "src"
$manifestEntries = @()
foreach ($pkg in $packages) {
    $manifestEntries += Resolve-PackageArtifact -SrcRoot $srcRoot -PkgName $pkg -Config $Configuration
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("morion-apidocgen-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

try {
    $manifestPath = Join-Path $tempDir "manifest.json"
    $manifestJson = $manifestEntries | ConvertTo-Json -Depth 3
    [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)

    $csprojContent = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <UseWindowsForms>true</UseWindowsForms>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>
'@

    $programCsContent = @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal sealed record ManifestEntry(string Package, string Dll, string Xml);

internal sealed class ApiDocument
{
    [JsonPropertyName("generatedAt")] public string GeneratedAt { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "1.2.0";
    [JsonPropertyName("packages")] public List<PackageEntry> Packages { get; set; } = [];
    [JsonPropertyName("namespaces")] public List<string> Namespaces { get; set; } = [];
    [JsonPropertyName("types")] public List<TypeEntry> Types { get; set; } = [];
}

internal sealed class PackageEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("typeCount")] public int TypeCount { get; set; }
    [JsonPropertyName("dllBytes")] public long DllBytes { get; set; }
}

internal sealed class InterfaceRef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("id")] public string? Id { get; set; }
}

internal sealed class ParamEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("typeId")] public string? TypeId { get; set; }
    [JsonPropertyName("modifier")] public string Modifier { get; set; } = "";
    [JsonPropertyName("defaultVal")] public string DefaultVal { get; set; } = "";
}

internal sealed class CtorEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("params")] public List<ParamEntry> Params { get; set; } = [];
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class PropEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("typeId")] public string? TypeId { get; set; }
    [JsonPropertyName("isStatic")] public bool IsStatic { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class MethodEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("returnType")] public string ReturnType { get; set; } = "";
    [JsonPropertyName("returnTypeId")] public string? ReturnTypeId { get; set; }
    [JsonPropertyName("isStatic")] public bool IsStatic { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("params")] public List<ParamEntry> Params { get; set; } = [];
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class EventEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("typeId")] public string? TypeId { get; set; }
    [JsonPropertyName("isStatic")] public bool IsStatic { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class FieldEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("typeId")] public string? TypeId { get; set; }
    [JsonPropertyName("isStatic")] public bool IsStatic { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class EnumValueEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

internal sealed class TypeEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
    [JsonPropertyName("ns")] public string Ns { get; set; } = "";
    [JsonPropertyName("pkg")] public string Pkg { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("decl")] public string Decl { get; set; } = "";
    [JsonPropertyName("baseType")] public string? BaseType { get; set; }
    [JsonPropertyName("baseTypeId")] public string? BaseTypeId { get; set; }
    [JsonPropertyName("interfaces")] public List<InterfaceRef> Interfaces { get; set; } = [];
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("ctors")] public List<CtorEntry> Ctors { get; set; } = [];
    [JsonPropertyName("props")] public List<PropEntry> Props { get; set; } = [];
    [JsonPropertyName("methods")] public List<MethodEntry> Methods { get; set; } = [];
    [JsonPropertyName("events")] public List<EventEntry> Events { get; set; } = [];
    [JsonPropertyName("fields")] public List<FieldEntry> Fields { get; set; } = [];
    [JsonPropertyName("enumValues")] public List<EnumValueEntry> EnumValues { get; set; } = [];
}

internal sealed class MorionLoadContext : AssemblyLoadContext
{
    private readonly Dictionary<string, string> _dllMap;
    private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.OrdinalIgnoreCase);

    public MorionLoadContext(IEnumerable<ManifestEntry> entries) : base(isCollectible: false)
    {
        _dllMap = entries.ToDictionary(e => e.Package, e => e.Dll, StringComparer.OrdinalIgnoreCase);
    }

    public Assembly LoadPackage(string packageName)
    {
        if (_loaded.TryGetValue(packageName, out var existing))
            return existing;

        var path = _dllMap[packageName];
        var asm = LoadFromAssemblyPath(path);
        _loaded[packageName] = asm;
        return asm;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (name is null) return null;
        if (_dllMap.ContainsKey(name)) return LoadPackage(name);
        if (name.Equals("System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("WindowsBase", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Presentation", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (_loaded.TryGetValue(name, out var cached)) return cached;
        foreach (var dll in _dllMap.Values)
        {
            var dir = Path.GetDirectoryName(dll);
            if (dir is null) continue;
            var candidate = Path.Combine(dir, name + ".dll");
            if (File.Exists(candidate))
            {
                var asm = LoadFromAssemblyPath(candidate);
                _loaded[name] = asm;
                return asm;
            }
        }
        var firstDll = _dllMap.Values.FirstOrDefault();
        if (firstDll is not null)
        {
            var repoDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(firstDll)!, "..", "..", "..", "..", ".."));
            string[] extraDirs =
            [
                Path.Combine(repoDir, "tests", "Morion.Graphics.Views.Avalonia.Tests", "bin", "Release", "net10.0"),
                Path.Combine(repoDir, "tests", "Morion.Graphics.Views.Maui.Tests", "bin", "Release", "net10.0"),
                Path.Combine(repoDir, "tests", "Morion.Graphics.Tests", "bin", "Release", "net10.0")
            ];
            foreach (var d in extraDirs)
            {
                var candidate = Path.Combine(d, name + ".dll");
                if (File.Exists(candidate))
                {
                    var asm = LoadFromAssemblyPath(candidate);
                    _loaded[name] = asm;
                    return asm;
                }
            }
        }
        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? @"C:\Users\JHSTC\.nuget\packages";
        var pkgDir = Path.Combine(nugetRoot, name.ToLowerInvariant());
        if (Directory.Exists(pkgDir))
        {
            var found = Directory.EnumerateFiles(pkgDir, name + ".dll", SearchOption.AllDirectories)
                .OrderByDescending(p => p.Contains("net10.0", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.Contains("net8.0", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (found is not null)
            {
                var asm = LoadFromAssemblyPath(found);
                _loaded[name] = asm;
                return asm;
            }
        }
        return null;
    }
}

internal static class Program
{
    private static readonly Dictionary<Type, string> BuiltInAliases = new()
    {
        [typeof(void)] = "void",
        [typeof(bool)] = "bool",
        [typeof(byte)] = "byte",
        [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short",
        [typeof(ushort)] = "ushort",
        [typeof(int)] = "int",
        [typeof(uint)] = "uint",
        [typeof(long)] = "long",
        [typeof(ulong)] = "ulong",
        [typeof(float)] = "float",
        [typeof(double)] = "double",
        [typeof(decimal)] = "decimal",
        [typeof(char)] = "char",
        [typeof(string)] = "string",
        [typeof(object)] = "object",
        [typeof(nint)] = "nint",
        [typeof(nuint)] = "nuint"
    };

    private static readonly Dictionary<string, string> XmlSummaries = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> XmlMemberFallback = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> TypeKeyToId = new(StringComparer.Ordinal);

    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: ApiDocGen <manifest.json> <output-api-data.js>");
            return 1;
        }

        var manifestPath = args[0];
        var outputPath = args[1];

        var utf8NoBom = new UTF8Encoding(false);
        var manifestJson = File.ReadAllText(manifestPath, utf8NoBom);
        var entries = JsonSerializer.Deserialize<List<ManifestEntry>>(manifestJson)
            ?? throw new InvalidOperationException("Manifest was empty.");

        // 1. Load all XML doc summaries strictly as UTF-8
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Xml) && File.Exists(entry.Xml))
            {
                LoadXmlDocs(entry.Xml, utf8NoBom);
            }
        }

        // 2. Load all 25 assemblies in a shared ALC so cross-assembly types unify cleanly
        var alc = new MorionLoadContext(entries);
        var loadedAssemblies = new List<(string Pkg, long DllBytes, Assembly Asm, List<Type> Types)>();
        var coreVersion = "1.2.0";

        foreach (var entry in entries)
        {
            var dllBytes = new FileInfo(entry.Dll).Length;
            var asm = alc.LoadPackage(entry.Package);
            if (entry.Package == "Morion.Graphics")
            {
                var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                if (infoAttr is not null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
                {
                    coreVersion = infoAttr.InformationalVersion.Split('+')[0];
                }
                else
                {
                    var v = asm.GetName().Version;
                    if (v is not null) coreVersion = $"{v.Major}.{v.Minor}.{v.Build}";
                }
            }

            var exported = asm.GetExportedTypes()
                .Where(t => !t.IsDefined(typeof(CompilerGeneratedAttribute), false))
                .Where(t => !string.IsNullOrWhiteSpace(t.Namespace))
                .Where(t => !t.Name.StartsWith("<", StringComparison.Ordinal))
                .OrderBy(t => t.Namespace, StringComparer.Ordinal)
                .ThenBy(t => GetDisplayShortName(t, includeGenericArgs: true), StringComparer.Ordinal)
                .ToList();

            loadedAssemblies.Add((entry.Package, dllBytes, asm, exported));

            foreach (var t in exported)
            {
                var id = GetTypeId(t);
                TypeKeyToId[GetMetadataTypeKey(t)] = id;
            }
        }

        // 3. Build API document
        var doc = new ApiDocument
        {
            GeneratedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Version = coreVersion
        };

        var namespaceSet = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (pkg, dllBytes, _, types) in loadedAssemblies)
        {
            doc.Packages.Add(new PackageEntry
            {
                Id = pkg,
                TypeCount = types.Count,
                DllBytes = dllBytes
            });

            foreach (var t in types)
            {
                var ns = t.Namespace ?? "";
                namespaceSet.Add(ns);
                doc.Types.Add(ExtractType(t, pkg));
            }
        }

        doc.Namespaces.AddRange(namespaceSet);
        doc.Types = doc.Types
            .OrderBy(t => t.Ns, StringComparer.Ordinal)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var json = JsonSerializer.Serialize(doc, jsonOpts);
        // Protect JS string literals against U+2028 / U+2029 line separators
        json = json.Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
        var jsContent = "window.MORION_API_DATA = " + json + ";\n";
        File.WriteAllText(outputPath, jsContent, utf8NoBom);

        var totalMembers = doc.Types.Sum(t =>
            t.Ctors.Count + t.Props.Count + t.Methods.Count +
            t.Events.Count + t.Fields.Count + t.EnumValues.Count);

        var totalBytes = doc.Packages.Sum(p => p.DllBytes);
        Console.WriteLine($"Generated {outputPath}");
        Console.WriteLine($"Version: {doc.Version} | Packages: {doc.Packages.Count} | Namespaces: {doc.Namespaces.Count} | Types: {doc.Types.Count} | Members: {totalMembers} | Total DLL Size: {totalBytes:N0} bytes ({totalBytes / 1024.0 / 1024.0:F2} MB)");
        foreach (var p in doc.Packages)
        {
            Console.WriteLine($"  - {p.Id}: {p.TypeCount} types, {p.DllBytes:N0} bytes ({p.DllBytes / 1024.0:F1} KB)");
        }
        return 0;
    }

    private static void LoadXmlDocs(string xmlPath, Encoding utf8)
    {
        using var reader = new StreamReader(xmlPath, utf8, detectEncodingFromByteOrderMarks: true);
        var xdoc = XDocument.Load(reader);
        var members = xdoc.Root?.Element("members")?.Elements("member");
        if (members is null) return;

        foreach (var m in members)
        {
            var name = m.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var summaryEl = m.Element("summary");
            if (summaryEl is null) continue;

            var formatted = FormatXmlNode(summaryEl);
            if (string.IsNullOrWhiteSpace(formatted)) continue;

            XmlSummaries[name] = formatted;

            // Record fallback key without parameter list for unambiguous methods
            var parenIdx = name.IndexOf('(');
            var noParams = parenIdx >= 0 ? name[..parenIdx] : name;
            if (!XmlMemberFallback.ContainsKey(noParams))
            {
                XmlMemberFallback[noParams] = formatted;
            }
            else
            {
                // Mark ambiguous
                XmlMemberFallback[noParams] = "";
            }
        }
    }

    private static string FormatXmlNode(XElement el)
    {
        var sb = new StringBuilder();
        AppendNodes(el.Nodes(), sb);
        var collapsed = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return collapsed;
    }

    private static void AppendNodes(IEnumerable<XNode> nodes, StringBuilder sb)
    {
        foreach (var node in nodes)
        {
            if (node is XText txt)
            {
                sb.Append(txt.Value);
            }
            else if (node is XElement child)
            {
                var tag = child.Name.LocalName;
                if (tag is "see" or "seealso")
                {
                    var langword = child.Attribute("langword")?.Value;
                    if (!string.IsNullOrEmpty(langword))
                    {
                        sb.Append('`').Append(langword).Append('`');
                        continue;
                    }
                    var cref = child.Attribute("cref")?.Value;
                    var inner = Regex.Replace(child.Value, @"\s+", " ").Trim();
                    if (!string.IsNullOrEmpty(cref))
                    {
                        var label = string.IsNullOrEmpty(inner) ? ShortLabelFromCref(cref) : inner;
                        sb.Append("[[").Append(cref).Append('|').Append(label).Append("]]");
                    }
                    else if (!string.IsNullOrEmpty(inner))
                    {
                        sb.Append(inner);
                    }
                }
                else if (tag is "c" or "code")
                {
                    var codeText = Regex.Replace(child.Value, @"\s+", " ").Trim();
                    if (!string.IsNullOrEmpty(codeText))
                        sb.Append('`').Append(codeText).Append('`');
                }
                else if (tag is "paramref" or "typeparamref")
                {
                    var pName = child.Attribute("name")?.Value;
                    if (!string.IsNullOrEmpty(pName))
                        sb.Append('`').Append(pName).Append('`');
                }
                else if (tag == "para")
                {
                    if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                    AppendNodes(child.Nodes(), sb);
                    sb.Append(' ');
                }
                else
                {
                    AppendNodes(child.Nodes(), sb);
                }
            }
        }
    }

    private static string ShortLabelFromCref(string cref)
    {
        var colon = cref.IndexOf(':');
        var raw = colon >= 0 ? cref[(colon + 1)..] : cref;
        var paren = raw.IndexOf('(');
        if (paren >= 0) raw = raw[..paren];
        raw = Regex.Replace(raw, @"`+\d+", "");
        var lastDot = raw.LastIndexOf('.');
        return lastDot >= 0 ? raw[(lastDot + 1)..] : raw;
    }

    private static string GetMetadataTypeKey(Type t)
    {
        if (t.IsGenericType && !t.IsGenericTypeDefinition)
            t = t.GetGenericTypeDefinition();
        return $"{t.Assembly.GetName().Name}|{t.FullName}";
    }

    private static string? ResolveMorionTypeId(Type? t)
    {
        if (t is null) return null;
        if (t.IsByRef) t = t.GetElementType()!;
        if (t.IsArray || t.IsPointer || t.IsGenericParameter) return null;

        // If Nullable<T>, do not treat Nullable<T> itself as a Morion type ID (matches existing schema where ColorF? has typeId: null)
        if (Nullable.GetUnderlyingType(t) is not null) return null;

        var key = GetMetadataTypeKey(t);
        return TypeKeyToId.TryGetValue(key, out var id) ? id : null;
    }

    private static string GetTypeId(Type t)
    {
        var ns = t.Namespace ?? "";
        var shortName = GetDisplayShortName(t, includeGenericArgs: true);
        return string.IsNullOrEmpty(ns) ? shortName : $"{ns}.{shortName}";
    }

    private static string GetDisplayShortName(Type t, bool includeGenericArgs)
    {
        if (t.IsNested && t.DeclaringType is not null)
        {
            var parent = GetDisplayShortName(t.DeclaringType, includeGenericArgs);
            var own = StripGenericArity(t.Name);
            if (includeGenericArgs && t.IsGenericType)
            {
                var parentArgCount = t.DeclaringType.IsGenericType ? t.DeclaringType.GetGenericArguments().Length : 0;
                var allArgs = t.GetGenericArguments();
                if (allArgs.Length > parentArgCount)
                {
                    var ownArgs = allArgs.Skip(parentArgCount).Select(FormatTypeName);
                    own += "<" + string.Join(", ", ownArgs) + ">";
                }
            }
            return $"{parent}.{own}";
        }

        var name = StripGenericArity(t.Name);
        if (includeGenericArgs && t.IsGenericType)
        {
            var args = t.GetGenericArguments().Select(FormatTypeName);
            name += "<" + string.Join(", ", args) + ">";
        }
        return name;
    }

    private static string StripGenericArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string FormatTypeName(Type t)
    {
        if (t.IsByRef) return FormatTypeName(t.GetElementType()!);
        if (t.IsPointer) return FormatTypeName(t.GetElementType()!) + "*";
        if (t.IsArray)
        {
            var rank = t.GetArrayRank();
            var commas = rank > 1 ? new string(',', rank - 1) : "";
            return FormatTypeName(t.GetElementType()!) + "[" + commas + "]";
        }
        if (t.IsGenericParameter) return t.Name;

        if (BuiltInAliases.TryGetValue(t, out var alias))
            return alias;

        var nullableUnderlying = Nullable.GetUnderlyingType(t);
        if (nullableUnderlying is not null)
            return FormatTypeName(nullableUnderlying) + "?";

        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            if (def.FullName is not null && def.FullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
            {
                return "(" + string.Join(", ", t.GetGenericArguments().Select(FormatTypeName)) + ")";
            }
            return GetDisplayShortName(t, includeGenericArgs: true);
        }

        return GetDisplayShortName(t, includeGenericArgs: false);
    }

    private static bool IsRecordType(Type t)
    {
        if (t.IsValueType)
        {
            return t.GetMethod("PrintMembers",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, [typeof(StringBuilder)], null) is not null;
        }
        return t.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly) is not null;
    }

    private static bool IsReadOnlyStruct(Type t)
    {
        return t.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");
    }

    private static string DetermineKind(Type t, bool isRecord)
    {
        if (t.IsInterface) return "interface";
        if (t.IsEnum) return "enum";
        if (typeof(MulticastDelegate).IsAssignableFrom(t) && t != typeof(MulticastDelegate)) return "delegate";

        if (t.IsValueType)
        {
            var isRo = IsReadOnlyStruct(t);
            if (t.IsByRefLike) return isRo ? "readonly ref struct" : "ref struct";
            if (isRecord) return isRo ? "readonly record struct" : "record struct";
            return isRo ? "readonly struct" : "struct";
        }

        if (t.IsAbstract && t.IsSealed) return "static class";
        if (isRecord)
        {
            if (t.IsAbstract) return "abstract record";
            if (t.IsSealed) return "sealed record";
            return "record";
        }
        if (t.IsAbstract) return "abstract class";
        if (t.IsSealed) return "sealed class";
        return "class";
    }

    private static TypeEntry ExtractType(Type t, string pkg)
    {
        var isRecord = IsRecordType(t);
        var kind = DetermineKind(t, isRecord);
        var id = GetTypeId(t);
        var shortName = GetDisplayShortName(t, includeGenericArgs: true);
        var ns = t.Namespace ?? "";

        string? baseTypeName = null;
        string? baseTypeId = null;
        if (!t.IsInterface && !t.IsEnum && kind != "delegate" && t.BaseType is not null
            && t.BaseType != typeof(object)
            && t.BaseType != typeof(ValueType)
            && t.BaseType != typeof(Enum)
            && t.BaseType != typeof(MulticastDelegate)
            && t.BaseType != typeof(Delegate))
        {
            baseTypeName = FormatTypeName(t.BaseType);
            baseTypeId = ResolveMorionTypeId(t.BaseType);
        }

        // Compute direct interfaces (excluding interfaces already implemented by baseType)
        var baseIfaces = t.BaseType is not null
            ? new HashSet<Type>(t.BaseType.GetInterfaces())
            : new HashSet<Type>();

        var allIfaces = t.GetInterfaces();
        var directIfaces = allIfaces
            .Where(i => !baseIfaces.Contains(i))
            .Where(i => i.IsPublic || i.IsNestedPublic)
            .OrderBy(i => FormatTypeName(i), StringComparer.Ordinal)
            .Select(i => new InterfaceRef
            {
                Name = FormatTypeName(i),
                Id = ResolveMorionTypeId(i)
            })
            .ToList();

        // Build declaration
        string decl;
        if (kind == "delegate")
        {
            var invoke = t.GetMethod("Invoke")!;
            var ret = FormatTypeName(invoke.ReturnType);
            var paramList = FormatParamList(invoke.GetParameters(), isExtension: false);
            decl = $"public delegate {ret} {shortName}({paramList});";
        }
        else if (t.IsEnum)
        {
            var underlying = Enum.GetUnderlyingType(t);
            decl = underlying == typeof(int)
                ? $"public enum {shortName}"
                : $"public enum {shortName} : {FormatTypeName(underlying)}";
        }
        else
        {
            var bases = new List<string>();
            if (baseTypeName is not null) bases.Add(baseTypeName);
            bases.AddRange(directIfaces.Select(i => i.Name));
            decl = bases.Count > 0
                ? $"public {kind} {shortName} : {string.Join(", ", bases)}"
                : $"public {kind} {shortName}";
        }

        var typeDocKey = "T:" + GetDocTypeName(t);
        var typeSummary = LookupXmlDoc(typeDocKey);

        var entry = new TypeEntry
        {
            Id = id,
            Name = shortName,
            FullName = id,
            Ns = ns,
            Pkg = pkg,
            Kind = kind,
            Decl = decl,
            BaseType = baseTypeName,
            BaseTypeId = baseTypeId,
            Interfaces = directIfaces,
            Summary = typeSummary
        };

        if (t.IsEnum)
        {
            var enumFields = t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var f in enumFields)
            {
                var raw = f.GetRawConstantValue();
                var valStr = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
                var fKey = $"F:{GetDocTypeName(t)}.{f.Name}";
                entry.EnumValues.Add(new EnumValueEntry
                {
                    Name = f.Name,
                    Value = valStr,
                    Summary = LookupXmlDoc(fKey)
                });
            }
            return entry;
        }

        if (kind == "delegate")
        {
            return entry;
        }

        const BindingFlags declaredPublic = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        // Constructors
        var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(c => !c.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .OrderBy(c => c.GetParameters().Length)
            .ThenBy(c => FormatParamList(c.GetParameters(), false), StringComparer.Ordinal);

        var ctorDisplayName = StripGenericArity(t.Name);
        foreach (var c in ctors)
        {
            var pInfos = c.GetParameters();
            var paramEntries = BuildParamEntries(pInfos, isExtension: false);
            var sig = $"public {ctorDisplayName}({FormatParamList(pInfos, false)})";
            var cKey = BuildMethodDocKey(t, "#ctor", 0, pInfos, null);
            var cSummary = LookupXmlDoc(cKey, fallbackKey: $"M:{GetDocTypeName(t)}.#ctor");
            if (string.IsNullOrEmpty(cSummary) && isRecord && pInfos.Length > 0)
            {
                cSummary = typeSummary;
            }
            entry.Ctors.Add(new CtorEntry
            {
                Name = ctorDisplayName,
                Sig = sig,
                Params = paramEntries,
                Summary = cSummary
            });
        }

        // Properties
        var props = t.GetProperties(declaredPublic)
            .Where(p => !p.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .Where(p => !(isRecord && p.Name == "EqualityContract"))
            .OrderBy(p => p.Name, StringComparer.Ordinal);

        foreach (var p in props)
        {
            var getM = p.GetGetMethod(nonPublic: false);
            var setM = p.GetSetMethod(nonPublic: false);
            if (getM is null && setM is null) continue;

            var isStatic = (getM ?? setM)!.IsStatic;
            var pType = FormatTypeName(p.PropertyType);
            var pTypeId = ResolveMorionTypeId(p.PropertyType);
            var idxParams = p.GetIndexParameters();

            var accessors = new List<string>();
            if (getM is not null) accessors.Add("get;");
            if (setM is not null)
            {
                var isInit = setM.ReturnParameter.GetRequiredCustomModifiers()
                    .Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");
                accessors.Add(isInit ? "init;" : "set;");
            }

            var staticMod = isStatic ? "static " : "";
            string propName = p.Name;
            string sig;
            string pKey;
            if (idxParams.Length > 0)
            {
                propName = "this[" + FormatParamList(idxParams, false) + "]";
                sig = $"public {staticMod}{pType} {propName} {{ {string.Join(" ", accessors)} }}";
                pKey = $"P:{GetDocTypeName(t)}.{p.Name}({string.Join(",", idxParams.Select(FormatDocParamType))})";
            }
            else
            {
                sig = $"public {staticMod}{pType} {p.Name} {{ {string.Join(" ", accessors)} }}";
                pKey = $"P:{GetDocTypeName(t)}.{p.Name}";
            }

            entry.Props.Add(new PropEntry
            {
                Name = propName,
                Type = pType,
                TypeId = pTypeId,
                IsStatic = isStatic,
                Sig = sig,
                Summary = LookupXmlDoc(pKey)
            });
        }

        // Methods
        var methods = t.GetMethods(declaredPublic)
            .Where(m => !m.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .Where(m => m.Name != "<Clone>$" && m.Name != "PrintMembers")
            .Where(m => !m.IsSpecialName || m.Name.StartsWith("op_", StringComparison.Ordinal))
            .Where(m => !(isRecord && IsSynthesizedRecordMethod(t, m)))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.GetParameters().Length)
            .ThenBy(m => FormatParamList(m.GetParameters(), false), StringComparer.Ordinal);

        foreach (var m in methods)
        {
            var isExt = m.IsStatic && m.IsDefined(typeof(ExtensionAttribute), false);
            var pInfos = m.GetParameters();
            var paramEntries = BuildParamEntries(pInfos, isExt);
            var retType = FormatTypeName(m.ReturnType);
            var retTypeId = ResolveMorionTypeId(m.ReturnType);
            var genSuffix = m.IsGenericMethod
                ? "<" + string.Join(", ", m.GetGenericArguments().Select(a => a.Name)) + ">"
                : "";
            var displayName = m.Name + genSuffix;
            var staticMod = m.IsStatic ? "static " : "";
            var sig = $"public {staticMod}{retType} {displayName}({FormatParamList(pInfos, isExt)})";

            var genArity = m.IsGenericMethod ? m.GetGenericArguments().Length : 0;
            var retDocSuffix = m.Name is "op_Implicit" or "op_Explicit" ? m.ReturnType : null;
            var mKey = BuildMethodDocKey(t, m.Name, genArity, pInfos, retDocSuffix);
            var fallback = $"M:{GetDocTypeName(t)}.{m.Name}{(genArity > 0 ? "``" + genArity : "")}";

            entry.Methods.Add(new MethodEntry
            {
                Name = displayName,
                ReturnType = retType,
                ReturnTypeId = retTypeId,
                IsStatic = m.IsStatic,
                Sig = sig,
                Params = paramEntries,
                Summary = LookupXmlDoc(mKey, fallbackKey: fallback)
            });
        }

        // Events
        var events = t.GetEvents(declaredPublic)
            .Where(e => !e.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .OrderBy(e => e.Name, StringComparer.Ordinal);

        foreach (var ev in events)
        {
            var evType = ev.EventHandlerType is not null ? FormatTypeName(ev.EventHandlerType) : "EventHandler";
            var evTypeId = ResolveMorionTypeId(ev.EventHandlerType);
            var isStatic = ev.AddMethod?.IsStatic ?? false;
            var staticMod = isStatic ? "static " : "";
            var sig = $"public {staticMod}event {evType} {ev.Name};";
            var eKey = $"E:{GetDocTypeName(t)}.{ev.Name}";

            entry.Events.Add(new EventEntry
            {
                Name = ev.Name,
                Type = evType,
                TypeId = evTypeId,
                IsStatic = isStatic,
                Sig = sig,
                Summary = LookupXmlDoc(eKey)
            });
        }

        // Fields
        var fields = t.GetFields(declaredPublic)
            .Where(f => !f.IsSpecialName)
            .Where(f => !f.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .OrderBy(f => f.Name, StringComparer.Ordinal);

        foreach (var f in fields)
        {
            var fType = FormatTypeName(f.FieldType);
            var fTypeId = ResolveMorionTypeId(f.FieldType);
            string sig;
            if (f.IsLiteral && !f.IsInitOnly)
            {
                var raw = f.GetRawConstantValue();
                sig = $"public const {fType} {f.Name} = {FormatLiteral(raw, f.FieldType)};";
            }
            else
            {
                var mods = new List<string> { "public" };
                if (f.IsStatic) mods.Add("static");
                if (f.IsInitOnly) mods.Add("readonly");
                sig = $"{string.Join(" ", mods)} {fType} {f.Name};";
            }
            var fKey = $"F:{GetDocTypeName(t)}.{f.Name}";

            entry.Fields.Add(new FieldEntry
            {
                Name = f.Name,
                Type = fType,
                TypeId = fTypeId,
                IsStatic = f.IsStatic,
                Sig = sig,
                Summary = LookupXmlDoc(fKey)
            });
        }

        return entry;
    }

    private static bool IsSynthesizedRecordMethod(Type t, MethodInfo m)
    {
        // Standard record methods that Roslyn synthesizes (some without [CompilerGenerated] on record structs)
        var p = m.GetParameters();
        if (m.Name is "op_Equality" or "op_Inequality" && p.Length == 2 && p[0].ParameterType == t && p[1].ParameterType == t)
            return true;
        if (m.Name == "Equals" && p.Length == 1 && (p[0].ParameterType == typeof(object) || p[0].ParameterType == t))
            return true;
        if (m.Name == "GetHashCode" && p.Length == 0)
            return true;
        if (m.Name == "ToString" && p.Length == 0 && !XmlSummaries.ContainsKey($"M:{GetDocTypeName(t)}.ToString"))
            return true;
        if (m.Name == "Deconstruct" && p.All(x => x.IsOut))
            return true;
        return false;
    }

    private static List<ParamEntry> BuildParamEntries(ParameterInfo[] parameters, bool isExtension)
    {
        var list = new List<ParamEntry>(parameters.Length);
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            var mod = GetParamModifier(p, isExtension && i == 0);
            var rawType = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
            var defVal = p.HasDefaultValue ? FormatLiteral(p.RawDefaultValue, rawType) : "";
            list.Add(new ParamEntry
            {
                Name = p.Name ?? $"arg{i}",
                Type = FormatTypeName(rawType),
                TypeId = ResolveMorionTypeId(rawType),
                Modifier = mod,
                DefaultVal = defVal
            });
        }
        return list;
    }

    private static string FormatParamList(ParameterInfo[] parameters, bool isExtension)
    {
        var parts = new List<string>(parameters.Length);
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            var mod = GetParamModifier(p, isExtension && i == 0);
            var rawType = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(mod)) sb.Append(mod).Append(' ');
            sb.Append(FormatTypeName(rawType)).Append(' ').Append(p.Name ?? $"arg{i}");
            if (p.HasDefaultValue)
            {
                sb.Append(" = ").Append(FormatLiteral(p.RawDefaultValue, rawType));
            }
            parts.Add(sb.ToString());
        }
        return string.Join(", ", parts);
    }

    private static string GetParamModifier(ParameterInfo p, bool isThisParam)
    {
        if (isThisParam) return "this";
        if (p.IsDefined(typeof(ParamArrayAttribute), false)) return "params";
        if (p.ParameterType.IsByRef)
        {
            if (p.IsOut && !p.IsIn) return "out";
            if (p.IsIn && !p.IsOut) return "in";
            return "ref";
        }
        return "";
    }

    private static string FormatLiteral(object? value, Type targetType)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (value is null || value == DBNull.Value)
        {
            if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null)
                return "default";
            return "null";
        }

        if (underlying.IsEnum)
        {
            var enumName = Enum.GetName(underlying, value);
            if (!string.IsNullOrEmpty(enumName))
                return $"{FormatTypeName(underlying)}.{enumName}";
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0";
        }

        return value switch
        {
            bool b => b ? "true" : "false",
            string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"",
            char c => "'" + c + "'",
            float f => float.IsNaN(f) ? "float.NaN"
                : float.IsPositiveInfinity(f) ? "float.PositiveInfinity"
                : float.IsNegativeInfinity(f) ? "float.NegativeInfinity"
                : f.ToString("G", CultureInfo.InvariantCulture) + "f",
            double d => double.IsNaN(d) ? "double.NaN"
                : double.IsPositiveInfinity(d) ? "double.PositiveInfinity"
                : double.IsNegativeInfinity(d) ? "double.NegativeInfinity"
                : d.ToString("G", CultureInfo.InvariantCulture) + "d",
            decimal dec => dec.ToString(CultureInfo.InvariantCulture) + "m",
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
            uint ui => ui.ToString(CultureInfo.InvariantCulture) + "u",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default"
        };
    }

    private static string LookupXmlDoc(string exactKey, string? fallbackKey = null)
    {
        if (XmlSummaries.TryGetValue(exactKey, out var exact) && !string.IsNullOrEmpty(exact))
            return exact;

        if (fallbackKey is not null && XmlMemberFallback.TryGetValue(fallbackKey, out var fb) && !string.IsNullOrEmpty(fb))
            return fb;

        return "";
    }

    private static string GetDocTypeName(Type t)
    {
        if (t.IsNested && t.DeclaringType is not null)
            return $"{GetDocTypeName(t.DeclaringType)}.{t.Name}";
        return string.IsNullOrEmpty(t.Namespace) ? t.Name : $"{t.Namespace}.{t.Name}";
    }

    private static string BuildMethodDocKey(Type declaringType, string methodName, int methodGenericArity, ParameterInfo[] parameters, Type? conversionReturnType)
    {
        var sb = new StringBuilder();
        sb.Append("M:").Append(GetDocTypeName(declaringType)).Append('.').Append(methodName);
        if (methodGenericArity > 0) sb.Append("``").Append(methodGenericArity);
        if (parameters.Length > 0)
        {
            sb.Append('(');
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(FormatDocParamType(parameters[i]));
            }
            sb.Append(')');
        }
        if (conversionReturnType is not null)
        {
            sb.Append('~').Append(FormatDocTypeRef(conversionReturnType));
        }
        return sb.ToString();
    }

    private static string FormatDocParamType(ParameterInfo p)
    {
        return FormatDocTypeRef(p.ParameterType);
    }

    private static string FormatDocTypeRef(Type t)
    {
        if (t.IsByRef) return FormatDocTypeRef(t.GetElementType()!) + "@";
        if (t.IsPointer) return FormatDocTypeRef(t.GetElementType()!) + "*";
        if (t.IsArray)
        {
            var rank = t.GetArrayRank();
            if (rank == 1) return FormatDocTypeRef(t.GetElementType()!) + "[]";
            return FormatDocTypeRef(t.GetElementType()!) + "[" + string.Join(",", Enumerable.Repeat("0:", rank)) + "]";
        }
        if (t.IsGenericParameter)
        {
            return (t.DeclaringMethod is not null ? "``" : "`") + t.GenericParameterPosition;
        }
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            var defName = StripGenericArity(GetDocTypeName(def));
            var args = t.GetGenericArguments().Select(FormatDocTypeRef);
            return $"{defName}{{{string.Join(",", args)}}}";
        }
        return GetDocTypeName(t);
    }
}
'@

    [System.IO.File]::WriteAllText((Join-Path $tempDir "ApiDocGen.csproj"), $csprojContent, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $tempDir "Program.cs"), $programCsContent, $utf8NoBom)

    $nugetRoot = if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $env:NUGET_PACKAGES
    } else {
        Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget\packages'
    }
    $nugetRootNormalized = ($nugetRoot.Replace('\', '/').TrimEnd('/')) + '/'
    $tempNuGetCfg = Join-Path $tempDir "nuget.config"
    $escapedNuGetRoot = [System.Security.SecurityElement]::Escape($nugetRoot)
    [System.IO.File]::WriteAllText($tempNuGetCfg, "<?xml version=`"1.0`" encoding=`"utf-8`"?><configuration><packageSources><clear /><add key=`"local`" value=`"$escapedNuGetRoot`" /></packageSources></configuration>", $utf8NoBom)
    & dotnet restore (Join-Path $tempDir "ApiDocGen.csproj") -m:1 --configfile $tempNuGetCfg -p:NuGetPackageRoot="$nugetRootNormalized" -p:NuGetAudit=false --disable-build-servers | Out-Null
    & dotnet build (Join-Path $tempDir "ApiDocGen.csproj") -c Release -m:1 --no-restore --disable-build-servers -p:UseSharedCompilation=false --nologo | Out-Null
    $apiExe = Join-Path $tempDir "bin\Release\net10.0-windows\ApiDocGen.exe"
    & $apiExe $manifestPath $OutputPath
    if ($LASTEXITCODE -ne 0) {
        throw "ApiDocGen failed with exit code $LASTEXITCODE"
    }
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
