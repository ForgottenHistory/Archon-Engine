// Thread audit: which Unity APIs that only work on the main thread can the simulation reach?
//
// Reads the compiled assemblies, walks every call reachable from the entry points (the time manager's hour) and
// reports each call that ends in a Unity native method not marked thread safe, with the chain of calls leading
// to it. See Docs/Planning/simulation-thread.md.
//
//   dotnet run --project Tools~/thread-audit -- --assemblies <Library/ScriptAssemblies> --unity <Editor/Data/Managed/UnityEngine>
//       --first-party Core,Engine,Assembly-CSharp --entry Core.Systems.TimeManager::AdvanceHour [--ignore Type::Method] [--all]
//       [--handoff Type::Method]
//
// A delegate handed to a hand-off method (default Core.Systems.SimulationThread::PostToMain) runs on the main
// thread, so the walk does not follow it: posting a call is how a finding is fixed.
//
// What it follows: direct calls; virtual and interface calls, to every override in the first-party assemblies;
// lambdas and method groups made in reachable code; events and delegate fields, to every handler any first-party
// code adds to them; iterators. What it cannot see: a callback stored in a collection by code the simulation
// does not reach and called from code it does, and anything reached by reflection. Over-reports where a virtual
// call has overrides the simulation never uses: --ignore cuts a method (and what only it reaches) out.
//
// It finds calls, not shared data: a presentation object the simulation only writes a plain field of is not
// reported (Allocator.Temp is not either: see TempMemory).

using Mono.Cecil;
using Mono.Cecil.Cil;

var assemblyDirs = new List<string>();
var firstParty = new HashSet<string>();
var entries = new List<string>();
var ignore = new HashSet<string>();
var handOffs = new HashSet<string>();
bool all = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--assemblies": assemblyDirs.Add(args[++i]); break;
        case "--unity": assemblyDirs.Add(args[++i]); break;
        case "--first-party": foreach (var n in args[++i].Split(',')) firstParty.Add(n.Trim()); break;
        case "--entry": entries.Add(args[++i]); break;
        case "--ignore": ignore.Add(args[++i]); break;
        case "--handoff": handOffs.Add(args[++i]); break;
        case "--all": all = true; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}
if (assemblyDirs.Count == 0 || firstParty.Count == 0 || entries.Count == 0)
{
    Console.Error.WriteLine("usage: --assemblies DIR --unity DIR --first-party A,B --entry Type::Method [--ignore Type::Method] [--all]");
    return 2;
}

if (handOffs.Count == 0) handOffs.Add("Core.Systems.SimulationThread::PostToMain");

var resolver = new DefaultAssemblyResolver();
foreach (var d in assemblyDirs) resolver.AddSearchDirectory(d);
var readerParameters = new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Deferred };

var modules = new List<ModuleDefinition>();
foreach (var name in firstParty)
{
    string path = assemblyDirs.Select(d => Path.Combine(d, name + ".dll")).FirstOrDefault(File.Exists);
    if (path == null) { Console.Error.WriteLine($"{name}.dll not found"); return 2; }
    modules.Add(resolver.Resolve(AssemblyNameReference.Parse(name), readerParameters).MainModule);
}

static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
{
    foreach (var t in types)
    {
        yield return t;
        foreach (var n in AllTypes(t.NestedTypes)) yield return n;
    }
}

bool IsFirstParty(MethodDefinition m) => firstParty.Contains(m.Module.Assembly.Name.Name);
static bool IsUnity(MethodDefinition m)
{
    string a = m.Module.Assembly.Name.Name;
    return a.StartsWith("UnityEngine") || a.StartsWith("Unity.") || a == "UnityEditor" || a.StartsWith("UnityEditor.");
}
static string Key(TypeReference type, string member) => type.Resolve()?.FullName + "::" + member;
static string Short(MethodDefinition m)
{
    string type = m.DeclaringType.FullName;
    int slash = type.IndexOf('/');
    string outer = slash < 0 ? type : type.Substring(0, slash);
    int dot = outer.LastIndexOf('.');
    return (dot < 0 ? type : type.Substring(dot + 1)) + "." + m.Name;
}
static MethodDefinition Resolve(MethodReference r)
{
    try { return r?.Resolve(); } catch { return null; }
}
static bool IsDelegate(TypeReference t)
{
    try
    {
        var d = t?.Resolve();
        return d != null && d.BaseType != null && (d.BaseType.FullName == "System.MulticastDelegate" || d.BaseType.FullName == "System.Delegate");
    }
    catch { return false; }
}

var firstPartyTypes = modules.SelectMany(m => AllTypes(m.Types)).ToList();

// Handlers added to an event or stored in a delegate field, anywhere in the first-party code
var handlers = new Dictionary<string, List<MethodDefinition>>();
void AddHandler(string key, MethodDefinition handler)
{
    if (!handlers.TryGetValue(key, out var list)) handlers[key] = list = new List<MethodDefinition>();
    if (!list.Contains(handler)) list.Add(handler);
}
// Overrides and implementations of each virtual or interface method
var overrides = new Dictionary<MethodDefinition, List<MethodDefinition>>();
void AddOverride(MethodDefinition baseMethod, MethodDefinition method)
{
    if (baseMethod == null || baseMethod == method) return;
    if (!overrides.TryGetValue(baseMethod, out var list)) overrides[baseMethod] = list = new List<MethodDefinition>();
    list.Add(method);
}
static IEnumerable<TypeDefinition> BasesAndInterfaces(TypeDefinition type)
{
    var seen = new HashSet<TypeDefinition>();
    var stack = new Stack<TypeDefinition>();
    stack.Push(type);
    while (stack.Count > 0)
    {
        var t = stack.Pop();
        TypeDefinition b = null;
        try { b = t.BaseType?.Resolve(); } catch { }
        if (b != null && seen.Add(b)) { stack.Push(b); yield return b; }
        foreach (var i in t.Interfaces)
        {
            TypeDefinition d = null;
            try { d = i.InterfaceType.Resolve(); } catch { }
            if (d != null && seen.Add(d)) { stack.Push(d); yield return d; }
        }
    }
}

foreach (var type in firstPartyTypes)
{
    var parents = type.Methods.Any(m => m.IsVirtual) ? BasesAndInterfaces(type).ToList() : null;
    foreach (var method in type.Methods)
    {
        if (method.IsVirtual)
        {
            foreach (var o in method.Overrides) AddOverride(Resolve(o), method);
            string name = method.Name;
            int dot = name.LastIndexOf('.'); // explicit interface implementation: Namespace.IFace.Method
            if (dot >= 0) name = name.Substring(dot + 1);
            foreach (var parent in parents)
                foreach (var candidate in parent.Methods)
                    if (candidate.IsVirtual && candidate.Name == name && candidate.Parameters.Count == method.Parameters.Count
                        && candidate.GenericParameters.Count == method.GenericParameters.Count)
                        AddOverride(candidate, method);
        }
        if (!method.HasBody) continue;
        MethodDefinition lastFunction = null;
        int lastFunctionAt = -100;
        var code = method.Body.Instructions;
        for (int i = 0; i < code.Count; i++)
        {
            var ins = code[i];
            if (ins.OpCode == OpCodes.Ldftn || ins.OpCode == OpCodes.Ldvirtftn)
            {
                lastFunction = Resolve(ins.Operand as MethodReference);
                lastFunctionAt = i;
            }
            else if (lastFunction != null && i - lastFunctionAt <= 6)
            {
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) && ins.Operand is MethodReference called
                    && called.Name.StartsWith("add_"))
                    AddHandler(Key(called.DeclaringType, called.Name.Substring(4)), lastFunction);
                else if ((ins.OpCode == OpCodes.Stfld || ins.OpCode == OpCodes.Stsfld) && ins.Operand is FieldReference stored
                         && IsDelegate(stored.FieldType))
                    AddHandler(Key(stored.DeclaringType, stored.Name), lastFunction);
            }
        }
    }
}

// Does a Unity method end in a native call that is not marked thread safe? Returns that native method.
var nativeLeaf = new Dictionary<MethodDefinition, MethodDefinition>();
static bool AttributesSayThreadSafe(ICustomAttributeProvider provider)
{
    if (provider == null || !provider.HasCustomAttributes) return false;
    foreach (var a in provider.CustomAttributes)
    {
        string name = a.AttributeType.Name;
        if (name == "ThreadSafeAttribute" || name == "ThreadAndSerializationSafeAttribute") return true;
        try
        {
            foreach (var p in a.Properties) if (p.Name == "IsThreadSafe" && p.Argument.Value is bool b && b) return true;
            foreach (var f in a.Fields) if (f.Name == "IsThreadSafe" && f.Argument.Value is bool b && b) return true;
            // FreeFunction(name, isFreeFunction, isThreadSafe), NativeMethod(name, isFreeFunction, isThreadSafe)
            if ((name == "FreeFunctionAttribute" || name == "NativeMethodAttribute") && a.ConstructorArguments.Count == 3
                && a.ConstructorArguments[2].Value is bool third && third) return true;
        }
        catch { }
    }
    return false;
}
static bool IsThreadSafe(MethodDefinition native)
{
    var type = native.DeclaringType;
    var candidates = new List<MethodDefinition> { native };
    if (native.Name.EndsWith("_Injected"))
    {
        string wrapper = native.Name.Substring(0, native.Name.Length - "_Injected".Length);
        candidates.AddRange(type.Methods.Where(m => m.Name == wrapper));
    }
    foreach (var m in candidates)
    {
        if (AttributesSayThreadSafe(m)) return true;
        foreach (var p in type.Properties)
            if ((p.GetMethod == m || p.SetMethod == m) && AttributesSayThreadSafe(p)) return true;
    }
    return false;
}
MethodDefinition NativeLeaf(MethodDefinition method, int depth)
{
    if (nativeLeaf.TryGetValue(method, out var known)) return known;
    nativeLeaf[method] = null; // while walking: a cycle answers "nothing found"
    MethodDefinition found = null;
    if (!method.HasBody)
    {
        // (a delegate's Invoke and constructor have no body either: the runtime's, not a native Unity call)
        if (!method.IsAbstract && !IsDelegate(method.DeclaringType) && (method.IsInternalCall || method.IsPInvokeImpl || method.RVA == 0) && !IsThreadSafe(method))
            found = method;
    }
    else if (depth < 24)
    {
        foreach (var ins in method.Body.Instructions)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Newobj) continue;
            var target = Resolve(ins.Operand as MethodReference);
            if (target == null || !IsUnity(target)) continue;
            found = NativeLeaf(target, depth + 1);
            if (found != null) break;
        }
    }
    nativeLeaf[method] = found;
    return found;
}

// Walk from the entry points
var cameFrom = new Dictionary<MethodDefinition, (MethodDefinition from, string how)>();
var queue = new Queue<MethodDefinition>();
void Reach(MethodDefinition method, MethodDefinition from, string how)
{
    if (method == null || !IsFirstParty(method) || cameFrom.ContainsKey(method)) return;
    if (ignore.Contains(method.DeclaringType.FullName + "::" + method.Name)) return;
    cameFrom[method] = (from, how);
    queue.Enqueue(method);
}
foreach (string entry in entries)
{
    int sep = entry.LastIndexOf("::");
    string typeName = entry.Substring(0, sep), methodName = entry.Substring(sep + 2);
    var found = firstPartyTypes.Where(t => t.FullName == typeName).SelectMany(t => t.Methods).Where(m => m.Name == methodName).ToList();
    if (found.Count == 0) { Console.Error.WriteLine($"entry {entry} not found"); return 2; }
    foreach (var m in found) Reach(m, null, "entry");
}

var findings = new List<(MethodDefinition site, MethodDefinition api, MethodDefinition native)>();
var reported = new HashSet<(MethodDefinition, MethodDefinition)>();
while (queue.Count > 0)
{
    var method = queue.Dequeue();
    if (!method.HasBody) continue;
    var body = method.Body.Instructions;
    // delegates handed to a hand-off method: the instructions that made or loaded them, a few before the call
    HashSet<Instruction> posted = null;
    for (int i = 0; i < body.Count; i++)
    {
        if ((body[i].OpCode != OpCodes.Call && body[i].OpCode != OpCodes.Callvirt) || !(body[i].Operand is MethodReference callee)) continue;
        if (!handOffs.Contains(callee.DeclaringType.FullName + "::" + callee.Name)) continue;
        posted ??= new HashSet<Instruction>();
        for (int j = i - 1; j >= 0 && j >= i - 16; j--)
        {
            var op = body[j].OpCode;
            if (op == OpCodes.Call || op == OpCodes.Callvirt) break; // an earlier statement
            posted.Add(body[j]);
        }
    }
    foreach (var ins in body)
    {
        if (posted != null && posted.Contains(ins)) continue;
        if (ins.Operand is MethodReference reference)
        {
            var target = Resolve(reference);
            if (target == null) continue;
            if (IsFirstParty(target))
            {
                Reach(target, method, "calls");
                if (target.IsVirtual && overrides.TryGetValue(target, out var list))
                    foreach (var o in list) Reach(o, method, "calls (override of " + Short(target) + ")");
                if (ins.OpCode == OpCodes.Newobj && target.DeclaringType.Name.Contains(">d__")) // iterator, async state machine (a closure's lambdas are followed where they are made)
                    foreach (var m in target.DeclaringType.Methods) Reach(m, method, "runs");
            }
            else if (IsUnity(target))
            {
                var native = NativeLeaf(target, 0);
                if (native != null && reported.Add((method, target))) findings.Add((method, target, native));
            }
        }
        else if (ins.Operand is FieldReference field
                 && (ins.OpCode == OpCodes.Ldfld || ins.OpCode == OpCodes.Ldsfld) && IsDelegate(field.FieldType)
                 && handlers.TryGetValue(Key(field.DeclaringType, field.Name), out var added))
        {
            foreach (var h in added) Reach(h, method, "raises " + field.Name + ", handled by");
        }
    }
}

string Chain(MethodDefinition site)
{
    var parts = new List<string>();
    var m = site;
    while (m != null)
    {
        var (from, how) = cameFrom[m];
        parts.Add(from == null ? Short(m) : Short(m) + "  <-" + (how == "calls" ? "" : " [" + how + "]"));
        m = from;
    }
    return string.Join(" ", parts);
}

Console.WriteLine($"{cameFrom.Count} methods reachable from {string.Join(", ", entries)}");
Console.WriteLine($"{findings.Count} calls into main-thread-only Unity APIs, from {findings.Select(f => f.site).Distinct().Count()} methods");
Console.WriteLine();
foreach (var group in findings.GroupBy(f => f.site.DeclaringType.FullName.Split('/')[0]).OrderBy(g => g.Key))
{
    Console.WriteLine(group.Key);
    foreach (var site in group.GroupBy(f => f.site).OrderBy(g => g.Key.Name))
    {
        var apis = site.Select(f => Short(f.api) + (f.native == f.api ? "" : " (" + f.native.Name + ")")).Distinct().ToList();
        int shown = all ? apis.Count : Math.Min(apis.Count, 6);
        Console.WriteLine("  " + Short(site.Key) + ": " + string.Join(", ", apis.Take(shown)) + (shown < apis.Count ? $", +{apis.Count - shown} more" : ""));
        Console.WriteLine("      " + Chain(site.Key));
    }
}
return findings.Count == 0 ? 0 : 1;
