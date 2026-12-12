// SPDX-License-Identifier: GPL-2.0-or-later
// StubGen: builds minimal "stub" reference assemblies from the game's generated Il2Cpp assemblies.
//
// It reads the compiled mod, collects every type/member the mod actually uses from the Il2Cpp assemblies,
// and writes copies of those assemblies that contain ONLY those types/members (plus what is needed to keep
// them well-formed: base types, interfaces, signature types, enum values, property/event shells).
// All method bodies, attributes and everything else are removed. The result is only good for compiling.
//
//   StubGen --mod FastMods.dll --il2cpp <Il2CppAssemblies> --search <dir>... [--refs <other.dll>...] --out <stubs dir>
//
// --refs: other assemblies the mod compiles against (e.g. LabFusion.dll). The C# compiler also needs the Il2Cpp
// types that appear in THEIR signatures (overload resolution), so those types are kept as empty shells.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Program
{
    static int Main(string[] args)
    {
        string mod = null, il2 = null, outDir = null;
        var search = new List<string>();
        var refs = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mod": mod = args[++i]; break;
                case "--il2cpp": il2 = args[++i]; break;
                case "--search": search.Add(args[++i]); break;
                case "--refs": refs.Add(args[++i]); break;
                case "--out": outDir = args[++i]; break;
                default: Console.Error.WriteLine("unknown argument " + args[i]); return 2;
            }
        }
        if (mod == null || il2 == null || outDir == null)
        {
            Console.Error.WriteLine("usage: StubGen --mod FastMods.dll --il2cpp <Il2CppAssemblies> [--search <dir>]... --out <dir>");
            return 2;
        }
        int rc = 0;
        var t = new Thread(() => rc = new Stubber(mod, il2, search, refs, outDir).Run(), 256 * 1024 * 1024);
        t.Start(); t.Join();
        return rc;
    }
}

sealed class Stubber
{
    readonly string modPath, il2Dir, outDir;
    readonly List<string> searchDirs, refDlls;
    readonly HashSet<string> stubNames;
    readonly DefaultAssemblyResolver resolver = new DefaultAssemblyResolver();
    readonly Dictionary<string, AssemblyDefinition> loaded = new Dictionary<string, AssemblyDefinition>();

    readonly HashSet<TypeDefinition> types = new HashSet<TypeDefinition>();
    readonly HashSet<MethodDefinition> methods = new HashSet<MethodDefinition>();
    readonly HashSet<FieldDefinition> fields = new HashSet<FieldDefinition>();
    readonly HashSet<PropertyDefinition> props = new HashSet<PropertyDefinition>();
    readonly HashSet<EventDefinition> events = new HashSet<EventDefinition>();
    int warnings;

    // Attributes that change how the C# compiler treats a member; everything else is dropped.
    static readonly HashSet<string> KeepAttrs = new HashSet<string>
    {
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Reflection.DefaultMemberAttribute",
        "System.FlagsAttribute",
        "System.ParamArrayAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
    };

    public Stubber(string mod, string il2, List<string> search, List<string> refs, string outDir)
    {
        modPath = mod; il2Dir = il2; this.outDir = outDir; searchDirs = search; refDlls = refs;
        stubNames = new HashSet<string>(Directory.GetFiles(il2, "*.dll").Select(f => Path.GetFileNameWithoutExtension(f)));
        resolver.AddSearchDirectory(il2);
        foreach (var d in search) resolver.AddSearchDirectory(d);
    }

    void Warn(string msg) { warnings++; Console.Error.WriteLine("warning: " + msg); }

    // ---------- scope helpers ----------
    bool IsStubScope(TypeReference tr)
    {
        var t = tr;
        while (t.DeclaringType != null) t = t.DeclaringType;
        switch (t.Scope)
        {
            case AssemblyNameReference an: return stubNames.Contains(an.Name);
            case ModuleDefinition md: return stubNames.Contains(md.Assembly.Name.Name);
            default: return false;
        }
    }
    bool IsStub(TypeDefinition td) => stubNames.Contains(td.Module.Assembly.Name.Name);

    T Safe<T>(Func<T> f, string what) where T : class
    {
        try { return f(); } catch (Exception e) { Warn($"could not resolve {what}: {e.Message}"); return null; }
    }

    // ---------- marking ----------
    void MarkType(TypeReference tr)
    {
        if (tr == null) return;
        switch (tr)
        {
            case GenericInstanceType g:
                MarkType(g.ElementType);
                foreach (var a in g.GenericArguments) MarkType(a);
                return;
            case GenericParameter _:
                return;
            case FunctionPointerType f:
                MarkType(f.ReturnType);
                foreach (var p in f.Parameters) MarkType(p.ParameterType);
                return;
            case TypeSpecification ts:
                MarkType(ts.ElementType);
                if (ts is IModifierType m) MarkType(m.ModifierType);
                return;
        }
        if (!IsStubScope(tr)) return;
        var td = Safe(() => tr.Resolve(), tr.FullName);
        if (td == null) { Warn("unresolved type " + tr.FullName); return; }
        MarkTypeDef(td);
    }

    void MarkTypeDef(TypeDefinition td)
    {
        if (!IsStub(td)) return;
        if (!types.Add(td)) return;
        if (td.DeclaringType != null) MarkTypeDef(td.DeclaringType);
        MarkType(td.BaseType);
        foreach (var i in td.Interfaces) MarkType(i.InterfaceType);
        MarkGenericParams(td.GenericParameters);
        // Compile-time constants are inlined by the compiler, so no reference to them exists in the mod's IL.
        foreach (var f in td.Fields)
            if (td.IsEnum || f.IsLiteral) MarkFieldDef(f);
    }

    void MarkGenericParams(IEnumerable<GenericParameter> gps)
    {
        foreach (var gp in gps)
            foreach (var c in gp.Constraints) MarkType(c.ConstraintType);
    }

    void MarkFieldDef(FieldDefinition fd)
    {
        if (!IsStub(fd.DeclaringType)) return;
        if (!fields.Add(fd)) return;
        MarkTypeDef(fd.DeclaringType);
        MarkType(fd.FieldType);
    }

    void MarkMethodDef(MethodDefinition md)
    {
        if (!IsStub(md.DeclaringType)) return;
        if (!methods.Add(md)) return;
        MarkTypeDef(md.DeclaringType);
        MarkType(md.ReturnType);
        foreach (var p in md.Parameters) MarkType(p.ParameterType);
        MarkGenericParams(md.GenericParameters);
        if (md.IsSpecialName)
        {
            // The C# compiler only treats get_X/set_X/add_X/remove_X as accessors if the property/event exists.
            foreach (var p in md.DeclaringType.Properties)
                if (p.GetMethod == md || p.SetMethod == md || p.OtherMethods.Contains(md))
                {
                    props.Add(p);
                    MarkType(p.PropertyType);
                    foreach (var pp in p.Parameters) MarkType(pp.ParameterType);
                }
            foreach (var e in md.DeclaringType.Events)
                if (e.AddMethod == md || e.RemoveMethod == md || e.InvokeMethod == md || e.OtherMethods.Contains(md))
                {
                    events.Add(e);
                    MarkType(e.EventType);
                }
        }
    }

    void MarkMethodRef(MethodReference mr)
    {
        if (mr == null) return;
        if (mr is GenericInstanceMethod gim)
        {
            foreach (var a in gim.GenericArguments) MarkType(a);
            MarkMethodRef(gim.ElementMethod);
            return;
        }
        MarkType(mr.DeclaringType);
        MarkType(mr.ReturnType);
        foreach (var p in mr.Parameters) MarkType(p.ParameterType);
        if (mr.DeclaringType is ArrayType) return;
        if (!IsStubScope(mr.DeclaringType is TypeSpecification s ? ElementOf(s) : mr.DeclaringType)) return;
        var md = Safe(() => mr.Resolve(), mr.FullName);
        if (md == null) { Warn("unresolved method " + mr.FullName); return; }
        MarkMethodDef(md);
    }

    void MarkFieldRef(FieldReference fr)
    {
        MarkType(fr.DeclaringType);
        MarkType(fr.FieldType);
        if (!IsStubScope(fr.DeclaringType is TypeSpecification s ? ElementOf(s) : fr.DeclaringType)) return;
        var fd = Safe(() => fr.Resolve(), fr.FullName);
        if (fd == null) { Warn("unresolved field " + fr.FullName); return; }
        MarkFieldDef(fd);
    }

    static TypeReference ElementOf(TypeSpecification s)
    {
        TypeReference t = s;
        while (t is TypeSpecification ts) t = ts.ElementType;
        return t;
    }

    // ---------- roots: everything the mod touches ----------
    void MarkAttribute(CustomAttribute ca)
    {
        MarkMethodRef(ca.Constructor);
        foreach (var a in ca.ConstructorArguments) MarkAttrArg(a);
        foreach (var a in ca.Fields) MarkAttrArg(a.Argument);
        foreach (var a in ca.Properties) MarkAttrArg(a.Argument);
    }
    void MarkAttrArg(CustomAttributeArgument a)
    {
        MarkType(a.Type);
        switch (a.Value)
        {
            case TypeReference t: MarkType(t); break;
            case CustomAttributeArgument inner: MarkAttrArg(inner); break;
            case CustomAttributeArgument[] arr: foreach (var x in arr) MarkAttrArg(x); break;
        }
    }
    void MarkAttributes(ICustomAttributeProvider p)
    {
        if (p.HasCustomAttributes) foreach (var ca in p.CustomAttributes) MarkAttribute(ca);
    }

    void MarkModMethod(MethodDefinition m)
    {
        MarkType(m.ReturnType);
        foreach (var p in m.Parameters) { MarkType(p.ParameterType); MarkAttributes(p); }
        MarkGenericParams(m.GenericParameters);
        MarkAttributes(m);
        if (!m.HasBody) return;
        foreach (var v in m.Body.Variables) MarkType(v.VariableType);
        foreach (var h in m.Body.ExceptionHandlers) MarkType(h.CatchType);
        foreach (var ins in m.Body.Instructions)
        {
            switch (ins.Operand)
            {
                case MethodReference mr: MarkMethodRef(mr); break;
                case FieldReference fr: MarkFieldRef(fr); break;
                case TypeReference tr: MarkType(tr); break;
                case CallSite cs:
                    MarkType(cs.ReturnType);
                    foreach (var p in cs.Parameters) MarkType(p.ParameterType);
                    break;
            }
        }
    }

    // If the mod subclasses/implements a stubbed type, the compiler needs every virtual/abstract member to override.
    void KeepOverridables(TypeDefinition modType)
    {
        for (var b = modType.BaseType; b != null;)
        {
            var bd = Safe(() => b.Resolve(), b.FullName);
            if (bd == null || !IsStub(bd)) break;
            MarkTypeDef(bd);
            foreach (var m in bd.Methods)
                if (m.IsVirtual || m.IsAbstract || (m.IsConstructor && !m.IsStatic)) MarkMethodDef(m);
            b = bd.BaseType;
        }
        foreach (var i in modType.Interfaces)
        {
            var id = Safe(() => i.InterfaceType.Resolve(), i.InterfaceType.FullName);
            if (id == null || !IsStub(id)) continue;
            MarkTypeDef(id);
            foreach (var m in id.Methods) MarkMethodDef(m);
        }
    }

    void MarkEverythingTheModUses(ModuleDefinition mod)
    {
        foreach (var td in mod.GetTypes())
        {
            MarkType(td.BaseType);
            foreach (var i in td.Interfaces) MarkType(i.InterfaceType);
            MarkGenericParams(td.GenericParameters);
            MarkAttributes(td);
            KeepOverridables(td);
            foreach (var f in td.Fields) { MarkType(f.FieldType); MarkAttributes(f); }
            foreach (var p in td.Properties) { MarkType(p.PropertyType); MarkAttributes(p); }
            foreach (var e in td.Events) { MarkType(e.EventType); MarkAttributes(e); }
            foreach (var m in td.Methods) MarkModMethod(m);
        }
        MarkAttributes(mod.Assembly);
        MarkAttributes(mod);
        // Backup: whatever the metadata tables reference (attribute constructors etc.).
        foreach (var mr in mod.GetMemberReferences())
        {
            if (mr is MethodReference m) MarkMethodRef(m);
            else if (mr is FieldReference f) MarkFieldRef(f);
        }
        foreach (var tr in mod.GetTypeReferences()) MarkType(tr);
    }

    // ---------- pruning ----------
    static bool Wanted(CustomAttribute ca) => KeepAttrs.Contains(ca.AttributeType.FullName);

    void FilterAttributes(ICustomAttributeProvider p)
    {
        if (!p.HasCustomAttributes) return;
        var keep = p.CustomAttributes.Where(Wanted).ToList();
        p.CustomAttributes.Clear();
        foreach (var ca in keep) p.CustomAttributes.Add(ca);
    }

    // Attributes we keep may live in a stubbed assembly themselves; make sure their types survive.
    void MarkKeptAttributeTypes()
    {
        int before;
        do
        {
            before = types.Count + methods.Count;
            foreach (var t in types.ToList())
            {
                foreach (var ca in t.CustomAttributes.Where(Wanted)) MarkMethodRef(ca.Constructor);
                foreach (var m in t.Methods.Where(methods.Contains).ToList())
                {
                    foreach (var ca in m.CustomAttributes.Where(Wanted)) MarkMethodRef(ca.Constructor);
                    foreach (var p in m.Parameters) foreach (var ca in p.CustomAttributes.Where(Wanted)) MarkMethodRef(ca.Constructor);
                }
            }
        } while (before != types.Count + methods.Count);
    }

    void PruneType(TypeDefinition t)
    {
        foreach (var n in t.NestedTypes.ToList())
        {
            if (types.Contains(n)) PruneType(n); else t.NestedTypes.Remove(n);
        }
        foreach (var m in t.Methods.ToList())
        {
            if (!methods.Contains(m)) { t.Methods.Remove(m); continue; }
            FilterAttributes(m);
            FilterAttributes(m.MethodReturnType);
            foreach (var p in m.Parameters) FilterAttributes(p);
            foreach (var gp in m.GenericParameters) { gp.CustomAttributes.Clear(); }
            m.Overrides.Clear();
            m.SecurityDeclarations.Clear();
            if (m.IsPInvokeImpl) { m.PInvokeInfo = null; m.IsPInvokeImpl = false; }
            if (!m.IsRuntime && !m.IsAbstract) { m.Body = null; m.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed; }
        }
        foreach (var f in t.Fields.ToList())
        {
            if (!fields.Contains(f)) { t.Fields.Remove(f); continue; }
            FilterAttributes(f);
            f.InitialValue = Array.Empty<byte>();
            if (f.HasLayoutInfo) f.Offset = -1;
            f.MarshalInfo = null;
        }
        foreach (var p in t.Properties.ToList())
        {
            if (!props.Contains(p)) { t.Properties.Remove(p); continue; }
            if (p.GetMethod != null && !methods.Contains(p.GetMethod)) p.GetMethod = null;
            if (p.SetMethod != null && !methods.Contains(p.SetMethod)) p.SetMethod = null;
            foreach (var o in p.OtherMethods.Where(o => !methods.Contains(o)).ToList()) p.OtherMethods.Remove(o);
            FilterAttributes(p);
        }
        foreach (var e in t.Events.ToList())
        {
            if (!events.Contains(e)) { t.Events.Remove(e); continue; }
            if (e.AddMethod != null && !methods.Contains(e.AddMethod)) e.AddMethod = null;
            if (e.RemoveMethod != null && !methods.Contains(e.RemoveMethod)) e.RemoveMethod = null;
            if (e.InvokeMethod != null && !methods.Contains(e.InvokeMethod)) e.InvokeMethod = null;
            foreach (var o in e.OtherMethods.Where(o => !methods.Contains(o)).ToList()) e.OtherMethods.Remove(o);
            FilterAttributes(e);
        }
        FilterAttributes(t);
        foreach (var gp in t.GenericParameters) gp.CustomAttributes.Clear();
        foreach (var i in t.Interfaces) i.CustomAttributes.Clear();
        t.SecurityDeclarations.Clear();
        // Field layout is irrelevant for compiling and the fields are mostly gone.
        t.Attributes = (t.Attributes & ~TypeAttributes.LayoutMask) | TypeAttributes.AutoLayout;
        t.PackingSize = -1; t.ClassSize = -1;
    }

    // ---------- driver ----------
    public int Run()
    {
        var rp = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };
        var mod = ModuleDefinition.ReadModule(modPath, rp);
        Console.WriteLine($"mod: {mod.Assembly.Name.Name}, stub-able assemblies: {stubNames.Count}");

        MarkEverythingTheModUses(mod);

        // Types from the Il2Cpp assemblies that other referenced assemblies use in their signatures.
        var direct = new HashSet<string>(mod.AssemblyReferences.Select(a => a.Name).Where(stubNames.Contains));
        foreach (var r in refDlls)
        {
            var rm = ModuleDefinition.ReadModule(r, rp);
            int before = types.Count;
            foreach (var tr in rm.GetTypeReferences())
            {
                var root = tr; while (root.DeclaringType != null) root = root.DeclaringType;
                if (root.Scope is AssemblyNameReference an && direct.Contains(an.Name)) MarkType(tr);
            }
            Console.WriteLine($"refs: {Path.GetFileName(r)} -> {types.Count - before} more types");
        }

        // Keep reading the Il2Cpp assemblies that got touched, and prune them.
        var touched = types.Select(t => t.Module.Assembly).Distinct().ToList();
        MarkKeptAttributeTypes();
        touched = types.Select(t => t.Module.Assembly).Distinct().ToList();

        Directory.CreateDirectory(outDir);
        foreach (var f in Directory.GetFiles(outDir, "*.dll")) File.Delete(f);
        long total = 0;
        foreach (var asm in touched.OrderBy(a => a.Name.Name))
        {
            var m = asm.MainModule;
            foreach (var t in m.Types.ToList())
            {
                if (t.Name == "<Module>") { foreach (var mm in t.Methods.ToList()) t.Methods.Remove(mm); foreach (var ff in t.Fields.ToList()) t.Fields.Remove(ff); continue; }
                if (types.Contains(t)) PruneType(t); else m.Types.Remove(t);
            }
            asm.CustomAttributes.Clear();
            asm.SecurityDeclarations.Clear();
            m.CustomAttributes.Clear();
            m.ExportedTypes.Clear();
            m.Resources.Clear();
            m.EntryPoint = null;
            m.Attributes &= ~ModuleAttributes.StrongNameSigned;
            var path = Path.Combine(outDir, asm.Name.Name + ".dll");
            asm.Write(path);
            long len = new FileInfo(path).Length;
            total += len;
            int kept = m.GetTypes().Count();
            Console.WriteLine($"  {asm.Name.Name,-32} {kept,4} types  {m.GetTypes().SelectMany(x => x.Methods).Count(),4} methods  {len,8:N0} bytes");
        }
        Console.WriteLine($"wrote {touched.Count} stub assemblies, {total:N0} bytes, {warnings} warnings -> {outDir}");
        return 0;
    }
}
