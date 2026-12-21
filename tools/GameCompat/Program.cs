using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Mod assemblies against a game install, read as metadata: compiled references, restricted access,
// GameInternals lookups and Harmony patch targets. Nothing is executed. README.md

string? gameRoot = null;
List<string> mods = [];
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--game" && i + 1 < args.Length) gameRoot = args[++i];
    else mods.Add(args[i]);
}
string? managed;
if (gameRoot == null)
{
    HashSet<string> matches = new(PathComparer());
    HashSet<string> visited = new(PathComparer());
    string[] starts = [Directory.GetCurrentDirectory(), AppContext.BaseDirectory];
    foreach (string start in starts)
    {
        for (DirectoryInfo? dir = new(start); dir != null && visited.Add(dir.FullName); dir = dir.Parent)
        {
            foreach (string candidate in FindManaged(dir.FullName))
                matches.Add(candidate);
        }
    }
    if (matches.Count > 1) return Ambiguous(matches);
    managed = matches.SingleOrDefault();
}
else
{
    gameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
    string explicitManaged = Path.Combine(gameRoot, "Managed");
    if (HasGameAssembly(explicitManaged))
    {
        managed = explicitManaged;
    }
    else
    {
        string[] matches = FindManaged(gameRoot).Distinct(PathComparer()).ToArray();
        if (matches.Length > 1) return Ambiguous(matches);
        managed = matches.SingleOrDefault();
    }
}
if (managed == null)
{
    Console.Error.WriteLine("No Mono game install found; pass --game <game folder, data folder or .app>.");
    return 2;
}
string bepinex = BepInExRoot(managed);
string plugins = Path.Combine(bepinex, "plugins");
if (mods.Count == 0 && Directory.Exists(plugins)) mods.AddRange(Directory.GetFiles(plugins, "*.dll"));
if (mods.Count == 0)
{
    Console.Error.WriteLine("No plugin DLLs found; pass the DLL paths to check.");
    return 2;
}

ModResolver resolver = new();
foreach (string dir in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(dir);
resolver.AddSearchDirectory(managed);
resolver.AddSearchDirectory(Path.Combine(bepinex, "core"));
resolver.AddSearchDirectory(plugins);
ReaderParameters reading = new() { AssemblyResolver = resolver };
List<AssemblyDefinition> checkedMods = mods.Select(path => AssemblyDefinition.ReadAssembly(path, reading)).ToList();
// The assemblies under check win over installed copies, so a fresh YourBuddy is checked against a fresh NPC.Core.
foreach (AssemblyDefinition mod in checkedMods) resolver.Add(mod);

Console.WriteLine($"Game: {managed}");
int missing = 0;
foreach (AssemblyDefinition mod in checkedMods)
{
    SortedSet<string> misses = new(StringComparer.Ordinal);
    ModuleDefinition module = mod.MainModule;
    foreach (AssemblyNameReference reference in module.AssemblyReferences.Where(r => !IsBcl(r.Name)))
    {
        if (Try(() => resolver.Resolve(reference)) == null) misses.Add($"assembly {reference.Name}");
    }
    int references = CheckReferences(module, misses);
    int restricted = CheckAccess(module, misses);
    int lookups = CheckLookups(module, misses);
    int patches = CheckPatches(module, misses);
    Console.WriteLine($"{Path.GetFileName(module.FileName)}: {references} references into game and plugin assemblies, " +
                      $"{restricted} restricted references, {lookups} GameInternals lookups, {patches} Harmony patches");
    foreach (string miss in misses) Console.WriteLine("  missing: " + miss);
    missing += misses.Count;
}
Console.WriteLine(missing == 0 ? "Everything the mods use is present." : $"{missing} missing.");
return missing == 0 ? 0 : 1;

static string BepInExRoot(string managed)
{
    DirectoryInfo managedDir = new(managed);
    DirectoryInfo data = managedDir.Parent ?? managedDir;
    if (data.Name == "Data" && data.Parent is { Name: "Resources" } resources &&
        resources.Parent is { Name: "Contents", Parent: { } bundle } &&
        bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
    {
        string inBundle = Path.Combine(bundle.FullName, "BepInEx");
        string? parent = bundle.Parent?.FullName;
        return parent != null && !Directory.Exists(Path.Combine(inBundle, "plugins"))
            ? Path.Combine(parent, "BepInEx")
            : inBundle;
    }

    return Path.Combine(data.Parent?.FullName ?? data.FullName, "BepInEx");
}

static StringComparer PathComparer() =>
    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

static int Ambiguous(IEnumerable<string> matches)
{
    Console.Error.WriteLine("Multiple game installs found; pass --game <game folder, data folder or .app>.");
    foreach (string match in matches.Order(PathComparer())) Console.Error.WriteLine($"  {match}");
    return 2;
}

static IEnumerable<string> FindManaged(string root)
{
    if (!Directory.Exists(root)) return [];
    IEnumerable<string> windows = Directory.EnumerateFiles(root, "*.exe")
        .Where(IsWindowsExecutable)
        .Select(exe => Path.Combine(root, Path.GetFileNameWithoutExtension(exe) + "_Data"));
    // Pair Linux ELF executables (*.x86_64) with <stem>_Data; also keep legacy spaced data names on non-Windows.
    IEnumerable<string> linux = Directory.EnumerateFiles(root, "*.x86_64")
        .Where(IsElfExecutable)
        .Select(elf => Path.Combine(root, Path.GetFileNameWithoutExtension(elf) + "_Data"));
    if (!OperatingSystem.IsWindows())
    {
        linux = linux.Concat(Directory.EnumerateDirectories(root, "Isolated Inhale*_Data"));
    }
    IEnumerable<string> mac = Directory.EnumerateDirectories(root, "*.app").Append(root)
        .Select(app => Path.Combine(app, "Contents", "Resources", "Data"));
    return windows.Concat(linux).Concat(mac)
        .Select(data => Path.Combine(data, "Managed"))
        .Where(HasGameAssembly)
        .Distinct(PathComparer());
}

static bool HasGameAssembly(string managed) => File.Exists(Path.Combine(managed, "Assembly-CSharp.dll"));

static bool IsElfExecutable(string path)
{
    try
    {
        using FileStream stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return stream.Read(magic) == 4 &&
               magic[0] == 0x7f && magic[1] == (byte)'E' && magic[2] == (byte)'L' && magic[3] == (byte)'F';
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

static bool IsWindowsExecutable(string path)
{
    try
    {
        using BinaryReader reader = new(File.OpenRead(path));
        if (reader.BaseStream.Length < 64 || reader.ReadUInt16() != 0x5a4d) return false;
        reader.BaseStream.Position = 60;
        int offset = reader.ReadInt32();
        if (offset < 64 || offset > reader.BaseStream.Length - 4) return false;
        reader.BaseStream.Position = offset;
        return reader.ReadUInt32() == 0x00004550;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

static bool IsBcl(string name) => name is "netstandard" or "mscorlib" ||
    name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal);

static bool External(IMetadataScope? scope) => scope is AssemblyNameReference assembly && !IsBcl(assembly.Name);

static T? Try<T>(Func<T?> resolve) where T : class
{
    try
    {
        return resolve();
    }
    catch (AssemblyResolutionException)
    {
        return null;
    }
}

// Every type, method and field the compiled code names in a game or plugin assembly. A miss here is a
// TypeLoadException or MissingMethodException the first time that code runs in the game.
static int CheckReferences(ModuleDefinition module, ISet<string> misses)
{
    int count = 0;
    foreach (TypeReference type in module.GetTypeReferences())
    {
        if (!External(type.Scope)) continue;
        count++;
        if (Try(type.Resolve) == null) misses.Add($"type {type.FullName} ({type.Scope.Name})");
    }
    foreach (MemberReference member in module.GetMemberReferences())
    {
        if (member.DeclaringType is ArrayType) continue;
        TypeReference owner = member.DeclaringType.GetElementType();
        if (!External(owner.Scope)) continue;
        count++;
        object? found = member switch
        {
            MethodReference method => Try(method.Resolve),
            FieldReference field => Try(field.Resolve),
            _ => member,
        };
        if (found == null) misses.Add($"{(member is FieldReference ? "field" : "method")} {member.FullName} ({owner.Scope.Name})");
    }
    return count;
}

// Non-public references compile only because AssemblyPublicizer emits IgnoresAccessChecksToAttribute.
// Missing that attribute leaves code that builds but throws TypeAccessException on first use.
static int CheckAccess(ModuleDefinition module, ISet<string> misses)
{
    HashSet<string> allowed = new(StringComparer.Ordinal);
    foreach (CustomAttribute attribute in module.Assembly.CustomAttributes)
    {
        if (attribute.AttributeType.FullName == "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute" &&
            attribute.ConstructorArguments.Count == 1 &&
            attribute.ConstructorArguments[0].Value is string target)
        {
            allowed.Add(target);
        }
    }

    string caller = module.Assembly.Name.Name;
    HashSet<string> bases = BaseTypeNames(module);
    Dictionary<string, List<string>> denied = new(StringComparer.Ordinal);
    int count = 0;

    void Require(string assembly, string symbol)
    {
        count++;
        if (!allowed.Contains(assembly))
        {
            if (!denied.TryGetValue(assembly, out List<string>? list))
                denied[assembly] = list = [];
            list.Add(symbol);
        }
    }

    foreach (TypeReference reference in module.GetTypeReferences())
    {
        if (!External(reference.Scope) || reference.FullName == "System.Runtime.CompilerServices.IsExternalInit") continue;
        TypeDefinition? type = Try(reference.Resolve);
        if (type != null && !TypeAccessible(type, bases, caller))
            Require(type.Module.Assembly.Name.Name, reference.FullName);
    }
    foreach (MemberReference member in module.GetMemberReferences())
    {
        if (member.DeclaringType is ArrayType) continue;
        if (!External(member.DeclaringType.GetElementType().Scope)) continue;
        TypeDefinition? declaring;
        int visibility;
        if (member is MethodReference methodReference && Try(methodReference.Resolve) is { } method)
        {
            declaring = method.DeclaringType;
            visibility = (int)(method.Attributes & MethodAttributes.MemberAccessMask);
        }
        else if (member is FieldReference fieldReference && Try(fieldReference.Resolve) is { } field)
        {
            declaring = field.DeclaringType;
            visibility = (int)(field.Attributes & FieldAttributes.FieldAccessMask);
        }
        else
        {
            continue;
        }
        bool friend = InternalsVisible(declaring.Module.Assembly, caller);
        if (!TypeAccessible(declaring, bases, caller) ||
            !MemberAccessible(visibility, bases.Contains(declaring.FullName), friend))
        {
            Require(declaring.Module.Assembly.Name.Name, member.FullName);
        }
    }
    foreach (KeyValuePair<string, List<string>> entry in denied)
        misses.Add($"access checks {entry.Key}: {entry.Value.Count} restricted references without IgnoresAccessChecksToAttribute (e.g. {entry.Value[0]})");
    return count;
}

static HashSet<string> BaseTypeNames(ModuleDefinition module)
{
    HashSet<string> names = new(StringComparer.Ordinal);
    foreach (TypeDefinition type in module.GetTypes())
    {
        for (TypeReference? current = type.BaseType; current != null; current = Try(current.Resolve)?.BaseType)
            names.Add(current.GetElementType().FullName);
    }
    return names;
}

static bool InternalsVisible(AssemblyDefinition target, string caller)
{
    foreach (CustomAttribute attribute in target.CustomAttributes)
    {
        if (attribute.AttributeType.FullName != "System.Runtime.CompilerServices.InternalsVisibleToAttribute" ||
            attribute.ConstructorArguments.Count != 1 ||
            attribute.ConstructorArguments[0].Value is not string granted) continue;
        int comma = granted.IndexOf(',');
        string name = (comma < 0 ? granted : granted[..comma]).Trim();
        if (string.Equals(name, caller, StringComparison.Ordinal)) return true;
    }
    return false;
}

static bool TypeAccessible(TypeDefinition type, HashSet<string> bases, string caller)
{
    bool friend = InternalsVisible(type.Module.Assembly, caller);
    if (type.IsNested)
    {
        if (!TypeAccessible(type.DeclaringType, bases, caller)) return false;
        bool derived = bases.Contains(type.DeclaringType.FullName);
        return (type.Attributes & Mono.Cecil.TypeAttributes.VisibilityMask) switch
        {
            Mono.Cecil.TypeAttributes.NestedPublic => true,
            Mono.Cecil.TypeAttributes.NestedFamily => derived,
            Mono.Cecil.TypeAttributes.NestedAssembly => friend,
            Mono.Cecil.TypeAttributes.NestedFamORAssem => derived || friend,
            Mono.Cecil.TypeAttributes.NestedFamANDAssem => derived && friend,
            _ => false,
        };
    }
    return (type.Attributes & Mono.Cecil.TypeAttributes.VisibilityMask) == Mono.Cecil.TypeAttributes.Public || friend;
}

static bool MemberAccessible(int visibility, bool derived, bool friend) => (MethodAttributes)visibility switch
{
    MethodAttributes.Public => true,
    MethodAttributes.Family => derived,
    MethodAttributes.Assembly => friend,
    MethodAttributes.FamORAssem => derived || friend,
    MethodAttributes.FamANDAssem => derived && friend,
    _ => false,
};

// GameInternals' Field<T>(typeof(X), "name", ...) and Method(typeof(X), "name", [types], ...), read from the IL.
// The count must equal the game log's "[internals] All N game members resolved."
static int CheckLookups(ModuleDefinition module, ISet<string> misses)
{
    int count = 0;
    foreach (TypeDefinition type in module.GetTypes().Where(t => Outermost(t).Name == "GameInternals"))
    {
        foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
        {
            (TypeReference Type, string Name)? pending = null;
            List<TypeReference> parameters = [];
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldtoken && ins.Operand is TypeReference token && IsTypeOf(ins.Next))
                {
                    // typeof(X) then a string names the member; typeof(X) stored into an array is a parameter type.
                    if (ins.Next.Next?.OpCode == OpCodes.Ldstr)
                    {
                        pending = (token, (string)ins.Next.Next.Operand);
                        parameters.Clear();
                    }
                    else if (pending != null)
                    {
                        parameters.Add(token);
                    }
                }
                else if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference call && pending is { } target &&
                         call.DeclaringType.Name == "GameInternals" && call.Name is "Field" or "Method")
                {
                    count++;
                    string? miss = call is GenericInstanceMethod generic
                        ? FieldMiss(target.Type, target.Name, generic.GenericArguments[0])
                        : MethodMiss(target.Type, target.Name, parameters);
                    if (miss != null) misses.Add($"{miss} (GameInternals.{type.Name})");
                    pending = null;
                }
            }
        }
    }
    return count;
}

static TypeDefinition Outermost(TypeDefinition type)
{
    while (type.DeclaringType != null) type = type.DeclaringType;
    return type;
}

static bool IsTypeOf(Instruction? ins) => ins?.OpCode == OpCodes.Call && ins.Operand is MethodReference { Name: "GetTypeFromHandle" };

// The type and its bases, as Type.GetField/GetMethod with Instance|Public|NonPublic search them:
// a base class's private members are not found.
static IEnumerable<(TypeDefinition Type, bool Declared)> Chain(TypeDefinition type)
{
    for (TypeDefinition? t = type; t != null; t = t.BaseType == null ? null : Try(t.BaseType.Resolve))
    {
        yield return (t, t == type);
    }
}

static string? FieldMiss(TypeReference owner, string name, TypeReference expected)
{
    TypeDefinition? type = Try(owner.Resolve);
    if (type == null) return $"type {owner.FullName}";
    FieldDefinition? field = Chain(type)
        .SelectMany(c => c.Type.Fields.Where(f => f.Name == name && !f.IsStatic && (c.Declared || !f.IsPrivate)))
        .FirstOrDefault();
    if (field == null) return $"field {owner.FullName}.{name}";
    if (field.FieldType is GenericParameter || Assignable(expected, field.FieldType)) return null;

    return $"field {owner.FullName}.{name} is {field.FieldType.FullName}, not {expected.FullName}";
}

static bool Assignable(TypeReference to, TypeReference from)
{
    if (to.FullName == from.FullName || to.FullName == "System.Object") return true;
    if (to is ArrayType toArray && from is ArrayType fromArray) return Assignable(toArray.ElementType, fromArray.ElementType);
    TypeDefinition? type = Try(from.Resolve);
    if (type == null) return false;
    if (type.Interfaces.Any(i => i.InterfaceType.FullName == to.FullName)) return true;

    return type.BaseType != null && Assignable(to, type.BaseType);
}

static string? MethodMiss(TypeReference owner, string name, List<TypeReference> parameters)
{
    TypeDefinition? type = Try(owner.Resolve);
    if (type == null) return $"type {owner.FullName}";
    bool found = Chain(type).Any(c => c.Type.Methods.Any(m =>
        m.Name == name && !m.IsStatic && (c.Declared || !m.IsPrivate) && SameParameters(m, parameters)));

    return found ? null : $"method {owner.FullName}.{name}({string.Join(", ", parameters.Select(p => p.Name))})";
}

static bool SameParameters(MethodDefinition method, IReadOnlyList<TypeReference> types) =>
    method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(types.Select(t => t.FullName));

// Harmony resolves [HarmonyPatch(typeof(X), "Name")] to X's one declared method of that name, and binds each
// ordinary parameter by name unless HarmonyArgument selects a different name or position.
static int CheckPatches(ModuleDefinition module, ISet<string> misses)
{
    int count = 0;
    foreach (TypeDefinition type in module.GetTypes())
    {
        PatchTarget outer = Target(type.CustomAttributes, default);
        var patches = from method in type.Methods
                      from target in MethodTargets(method, outer)
                      select (method, target);
        foreach ((MethodDefinition patch, PatchTarget target) in patches)
        {
            count++;
            string label = $"patch {type.Name}.{patch.Name}";
            if (target.Type == null || target.Name == null)
            {
                misses.Add($"{label}: its attributes do not name a type and method, so it cannot be checked");
                continue;
            }
            TypeDefinition? owner = Try(target.Type.Resolve);
            if (owner == null)
            {
                misses.Add($"type {target.Type.FullName} ({label})");
                continue;
            }
            List<MethodDefinition> originals = owner.Methods
                .Where(m => m.Name == target.Name && (target.Parameters == null || SameParameters(m, target.Parameters)))
                .ToList();
            if (originals.Count != 1)
            {
                misses.Add(originals.Count == 0
                    ? $"method {owner.FullName}.{target.Name} ({label})"
                    : $"method {owner.FullName}.{target.Name} is overloaded; {label} must name its parameter types");
                continue;
            }
            foreach (ParameterDefinition parameter in patch.Parameters)
            {
                var mapping = parameter.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "HarmonyLib.HarmonyArgument");
                object? selector = mapping?.ConstructorArguments.FirstOrDefault().Value;
                if (selector is int index)
                {
                    if (index < 0 || index >= originals[0].Parameters.Count)
                        misses.Add($"parameter index {index} of {owner.FullName}.{target.Name} ({label})");
                    continue;
                }
                string name = selector as string ?? parameter.Name;
                if (name.StartsWith("___", StringComparison.Ordinal))
                {
                    if (Chain(owner).All(c => c.Type.Fields.All(f => f.Name != name[3..])))
                        misses.Add($"field {owner.FullName}.{name[3..]} ({label})");
                }
                else if (!name.StartsWith("__", StringComparison.Ordinal) && originals[0].Parameters.All(p => p.Name != name))
                {
                    misses.Add($"parameter '{name}' of {owner.FullName}.{target.Name} ({label})");
                }
            }
        }
    }
    return count;
}

static bool IsHarmonyPatch(CustomAttribute attribute) => attribute.AttributeType.FullName == "HarmonyLib.HarmonyPatch";

static IEnumerable<PatchTarget> MethodTargets(MethodDefinition method, PatchTarget outer)
{
    CustomAttribute[] attributes = method.CustomAttributes.Where(IsHarmonyPatch).ToArray();
    if (attributes.Length == 0) return [];

    // HarmonyX accepts multiple complete target attributes on one patch method.
    PatchTarget[] targets = attributes.Select(attribute => Target([attribute], default)).ToArray();
    if (targets.All(target => target.Type != null && target.Name != null)) return targets;

    return [Target(attributes, outer)];
}

static PatchTarget Target(IEnumerable<CustomAttribute> attributes, PatchTarget inherited)
{
    PatchTarget target = inherited;
    foreach (CustomAttribute attribute in attributes.Where(IsHarmonyPatch))
    {
        foreach (CustomAttributeArgument argument in attribute.ConstructorArguments)
        {
            switch (argument.Value)
            {
                case TypeReference type:
                    target.Type = type;
                    break;
                case string name:
                    target.Name = name;
                    break;
                case CustomAttributeArgument[] types:
                    target.Parameters = types.Select(t => (TypeReference)t.Value).ToArray();
                    break;
            }
        }
    }
    return target;
}

internal sealed class ModResolver : DefaultAssemblyResolver
{
    internal void Add(AssemblyDefinition assembly) => RegisterAssembly(assembly);
}

internal record struct PatchTarget(TypeReference? Type, string? Name, TypeReference[]? Parameters);
