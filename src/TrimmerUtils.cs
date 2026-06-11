using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IdeaVoyager.AssemblyTrimmer;

/// <summary>
/// Analyses which types from a set of library assemblies are actually used
/// by an application, then removes all unused types from those libraries.
///
/// Handles:
///   - Static classes / extension methods
///   - Inheritance chains (base classes, interfaces)
///   - Custom attributes
///   - Compiler-generated nested types (closures, iterators, delegate caches)
///   - Generic method type arguments (e.g. AddSingleton&lt;IFoo, FooImpl&gt;)
///   - Transitive cross-assembly dependencies
/// </summary>
internal sealed class AssemblyTrimmer(bool verbose)
{
    public void TrimAll(string appPath, IReadOnlyList<string> libraryPaths, bool dryRun)
    {
        var readerParameters = new ReaderParameters { ReadSymbols = false };
        
        using var appAssembly = AssemblyDefinition.ReadAssembly(appPath, readerParameters);
        
        var libraryAssemblies = libraryPaths
            .Select(x => AssemblyDefinition.ReadAssembly(x, readerParameters))
            .ToDictionary(x => x.Name.Name);
        
        try
        {
            // # Step 1: index all types (including nested) per library.
            // Nested types must be included: the compiler generates closures,
            // iterators and delegate caches as nested types of their parent.
            
            var allTypes = new Dictionary<string, Dictionary<string, TypeDefinition>>();
            
            foreach (var libraryAssembly in libraryAssemblies)
            {
                var typeDefinitions = new Dictionary<string, TypeDefinition>();
                
                foreach (var type in libraryAssembly.Value.MainModule.Types)
                    IndexTypeRecursive(type, typeDefinitions);
                
                allTypes[libraryAssembly.Key] = typeDefinitions;
            }
            
            // # Step 2: library name set for fast lookup
            
            var libraryNames = new HashSet<string>(libraryAssemblies.Keys);
            var usedTypes    = new Dictionary<string, HashSet<string>>();
            
            foreach (var name in libraryNames)
                usedTypes[name] = [];
            
            // # Step 3: seed - scan application IL
            
            CollectUsedTypesFromAssembly(appAssembly, libraryNames, usedTypes);
            
            // # Step 4: expand transitively across all libraries.
            // A type in one library may reference types in another library.
            // Repeat until no new types are discovered.
            
            int previousCount;
            
            do
            {
                previousCount = usedTypes.Values.Sum(x => x.Count);
                
                foreach (var libraryName in libraryNames)
                {
                    if (!usedTypes.TryGetValue(libraryName, out var typeNames) ||
                        !allTypes .TryGetValue(libraryName, out var libraryAllTypes))
                        continue;
                    
                    foreach (var typeName in typeNames.ToArray())
                    {
                        if (!libraryAllTypes.TryGetValue(typeName, out var typeDefinition))
                            continue;
                        
                        CollectUsedTypesFromType(typeDefinition, libraryNames, usedTypes);
                    }
                }
            } while (usedTypes.Values.Sum(x => x.Count) != previousCount);
            
            // # Step 5: keep base classes and interfaces of used types
            
            foreach (var libraryName in libraryNames)
            {
                if (!usedTypes.TryGetValue(libraryName, out var typeNames) ||
                    !allTypes .TryGetValue(libraryName, out var libAllTypes))
                    continue;
                
                ExpandInheritanceChain(libAllTypes, typeNames);
            }
            
            // # Step 5b: keep all nested types of surviving types.
            // If a type survives, all its nested types must survive too -
            // method bodies reference their own compiler-generated nested types.
            
            foreach (var libraryName in libraryNames)
            {
                if (!usedTypes.TryGetValue(libraryName, out var typeNames) ||
                    !allTypes .TryGetValue(libraryName, out var libraryAllTypes))
                    continue;
                
                var changed = false;
                
                do
                {
                    foreach (var typeDef in libraryAllTypes.Values.ToArray())
                    {
                        if (!typeNames.Contains(typeDef.FullName))
                            continue;
                        
                        foreach (var nested in typeDef.NestedTypes)
                        {
                            if (typeNames.Add(nested.FullName))
                                changed = true;
                        }
                    }
                } while (changed);
            }
            
            // # Step 6: release library file handles before writing
            
            foreach (var assembly in libraryAssemblies.Values)
                assembly.Dispose();
            
            libraryAssemblies.Clear();
            
            // # Step 7: report + write
            
            foreach (var libraryPath in libraryPaths)
            {
                var libraryFileName = Path.GetFileNameWithoutExtension(libraryPath);
                
                if (!allTypes.TryGetValue(libraryFileName, out var libraryAllTypes))
                    continue;
                
                if (!usedTypes.TryGetValue(libraryFileName, out var kept))
                    kept = [];
                
                var toRemove = libraryAllTypes.Keys
                    .Except(kept)
                    .Where(n => !IsCompilerInternalType(n))
                    .OrderBy(n => n)
                    .ToArray();
                
                var toKeep = kept
                    .Where(n => libraryAllTypes.ContainsKey(n))
                    .OrderBy(n => n)
                    .ToArray();
                
                Report(libraryPath, libraryAllTypes, toKeep, toRemove);
                
                // .exe assemblies are scanned for type references but not
                // rewritten — they may contain resources and bootstrapping
                // logic that is not visible through IL analysis alone.
                if (libraryPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("  [SKIP] .exe assembly — scanned but not rewritten: " + Path.GetFileName(libraryPath));
                    Console.WriteLine();
                    continue;
                }
                
                if (dryRun)
                    continue;
                
                if (toRemove.Length is 0)
                {
                    Console.WriteLine("  [SKIP] Nothing to remove in " + Path.GetFileName(libraryPath));
                    continue;
                }
                
                WriteAssembly(libraryPath, toRemove);
            }
            
            if (dryRun)
                Console.WriteLine("[DRY RUN] No files written.");
        }
        finally
        {
            foreach (var asm in libraryAssemblies.Values) asm.Dispose();
            libraryAssemblies.Clear();
        }
    }
    
    private void Report(
        string libraryPath,
        Dictionary<string, TypeDefinition> libraryAllTypes,
        IReadOnlyList<string> toKeep,
        IReadOnlyList<string> toRemove)
    {
        Console.WriteLine("┌─ " + Path.GetFileName(libraryPath));
        Console.WriteLine("│  Total types : " + libraryAllTypes.Count);
        Console.WriteLine("│  Keep        : " + toKeep.Count);
        Console.WriteLine("│  Remove      : " + toRemove.Count);
        
        if (verbose && toKeep.Count > 0)
        {
            Console.WriteLine("│  KEEPING:");
            
            foreach (var x in toKeep)
                Console.WriteLine("│    + " + x);
        }
        
        if (toRemove.Count > 0)
        {
            Console.WriteLine("│  REMOVING:");
            
            foreach (var x in toRemove)
                Console.WriteLine("│    - " + x);
        }
        
        Console.WriteLine("└──────────────────────────────────────────");
        Console.WriteLine();
    }
    
    private static void WriteAssembly(
        string libPath,
        IEnumerable<string> typeNamesToRemove)
    {
        var tempPath = libPath + ".tmp";
        
        // ReadingMode.Immediate forces Cecil to resolve all method bodies
        // up-front. Without this, lazy resolution during Write fails when
        // it encounters a token that references a type we removed.
        
        var immediateParams = new ReaderParameters
        {
            ReadSymbols = false,
            ReadingMode = ReadingMode.Immediate,
        };
        
        using (var assembly = AssemblyDefinition.ReadAssembly(libPath, immediateParams))
        {
            var removeSet = new HashSet<string>(
                typeNamesToRemove.Where(n => !IsCompilerInternalType(n)));
            
            // 1. Remove types
            
            foreach (var name in removeSet)
            {
                var type = assembly.MainModule.Types.FirstOrDefault(t => t.FullName == name);
                
                if (type is not null)
                    assembly.MainModule.Types.Remove(type);
            }
            
            // Build the full set of surviving type names (including nested)
            
            var survivingTypeNames = new HashSet<string>();
            
            foreach (var t in assembly.MainModule.Types)
                IndexTypeRecursive(t, survivingTypeNames);
            
            // 2. Clear EntryPoint if its declaring type was removed
            
            var epType = assembly.MainModule.EntryPoint?.DeclaringType;
            if (epType is not null && !survivingTypeNames.Contains(epType.FullName))
            {
                Console.WriteLine("  [INFO] Clearing EntryPoint (declaring type removed): " + epType.FullName + "::" + assembly.MainModule.EntryPoint?.Name);
                assembly.MainModule.EntryPoint = null;
            }
            
            // 3. Clear method bodies that reference removed types
            
            foreach (var type in assembly.MainModule.Types)
                StripDanglingMethodBodies(type, survivingTypeNames);
            
            // 4. Remove custom attributes that reference removed types
            
            StripDanglingAttributes(assembly.MainModule, survivingTypeNames);
            
            assembly.Write(tempPath);
        }
        
        File.Replace(tempPath, libPath, libPath + ".bak");
        
        Console.WriteLine("[OK] " + Path.GetFileName(libPath) + " — trimmed and saved.");
        Console.WriteLine("     Backup: " + libPath + ".bak");
        Console.WriteLine();
    }
    
    // ------------------------------------------------------------------ //
    
    /// <summary>
    /// Clears the body of any method that references a type not present in
    /// <paramref name="survivingTypeNames"/>. This prevents Cecil from
    /// failing on unresolvable tokens when writing the assembly.
    /// </summary>
    private static void StripDanglingMethodBodies(
        TypeDefinition type,
        HashSet<string> survivingTypeNames)
    {
        foreach (var method in type.Methods)
        {
            if (!method.HasBody) continue;
            
            var dangling = false;
            string? danglingReference = null;
            
            foreach (var instr in method.Body.Instructions)
            {
                var refType = instr.Operand switch
                {
                    TypeReference   x => x,
                    FieldReference  x => x.DeclaringType,
                    MethodReference x => x.DeclaringType,
                    _ => null
                };
                
                if (refType is null)
                    continue;
                
                while (refType is GenericInstanceType instanceType)
                    refType = instanceType.ElementType;
                
                while (refType is ArrayType arrayType)
                    refType = arrayType.ElementType;
                
                if (refType is GenericParameter)
                    continue;
                
                var scope = refType.Scope;
                
                if (scope is null)
                    continue;
                
                var isLocal = scope is ModuleDefinition || (
                    scope is AssemblyNameReference reference &&
                    string.Equals(reference.Name, type.Module.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase));
                
                if (!isLocal || survivingTypeNames.Contains(refType.FullName))
                    continue;
                
                dangling = true;
                danglingReference = refType.FullName + " (scope=" + scope.Name + ")";
                
                break;
            }
            
            if (!dangling)
                continue;
            
            Console.WriteLine("  [WARN] Clearing dangling body: " + type.FullName + "." + method.Name);
            Console.WriteLine("         Reason: references removed type " + danglingReference);
            
            method.Body = new MethodBody(method);
        }
        
        foreach (var nested in type.NestedTypes)
            StripDanglingMethodBodies(nested, survivingTypeNames);
    }
    
    /// <summary>
    /// Returns true for compiler-generated and runtime-infrastructure types
    /// that must never be removed regardless of whether the application
    /// references them directly.
    /// </summary>
    private static bool IsCompilerInternalType(string fullName)
    {
        switch (fullName)
        {
            case "<PrivateImplementationDetails>":
            case "System.Runtime.CompilerServices.NullableAttribute":
            case "System.Runtime.CompilerServices.NullableContextAttribute":
            case "System.Runtime.CompilerServices.NullablePublicOnlyAttribute":
            case "Microsoft.CodeAnalysis.EmbeddedAttribute":
            case "System.Runtime.CompilerServices.EmbeddedAttribute":
            case "System.Runtime.CompilerServices.RefSafetyRulesAttribute":
            case "System.Runtime.CompilerServices.IsReadOnlyAttribute":
            case "System.Runtime.CompilerServices.IsUnmanagedAttribute":
            case "System.Runtime.CompilerServices.IsByRefLikeAttribute":
            case "System.Runtime.CompilerServices.IsExternalInit":
                return true;
        }
        
        // Top-level compiler-generated types start with <
        
        if (fullName.StartsWith("<"))
            return true;
        
        // Nested compiler-generated types: Cecil uses '/' as nesting separator,
        // e.g. MyClass/<>c__DisplayClass0_0 or MyClass/<MethodName>d__5
        
        var slash = fullName.LastIndexOf('/');
        return slash >= 0 && fullName.Substring(slash + 1).StartsWith("<");
    }
    
    /// <summary>
    /// Adds <paramref name="typeDefinition"/> and all its nested types recursively
    /// into <paramref name="typeDefinitions"/>.
    /// </summary>
    private static void IndexTypeRecursive(
        TypeDefinition typeDefinition,
        Dictionary<string, TypeDefinition> typeDefinitions)
    {
        if (typeDefinition.FullName is "<Module>")
            return;
        
        typeDefinitions[typeDefinition.FullName] = typeDefinition;
        
        foreach (var nested in typeDefinition.NestedTypes)
            IndexTypeRecursive(nested, typeDefinitions);
    }
    
    /// <summary>
    /// Adds <paramref name="typeDefinition"/> and all its nested types recursively
    /// into <paramref name="typeNames"/>.
    /// </summary>
    private static void IndexTypeRecursive(TypeDefinition typeDefinition, HashSet<string> typeNames)
    {
        if (typeDefinition.FullName is "<Module>")
            return;
        
        typeNames.Add(typeDefinition.FullName);
        
        foreach (var nestedType in typeDefinition.NestedTypes)
            IndexTypeRecursive(nestedType, typeNames);
    }
    
    /// <summary>
    /// Removes custom attributes that reference types no longer present in
    /// the module — either as the attribute class itself or as typeof()
    /// arguments inside the attribute.
    /// </summary>
    private static void StripDanglingAttributes(
        ModuleDefinition module,
        HashSet<string> survivingTypeNames)
    {
        Clean(module.Assembly);
        Clean(module);
        
        foreach (var type in module.Types)
            CleanType(type, Clean);
        
        return;
        
        bool IsDangling(CustomAttribute attribute)
        {
            if (IsDeletedLocalType(attribute.Constructor?.DeclaringType))
                return true;
            
            if (attribute.HasConstructorArguments)
            {
                foreach (var argument in attribute.ConstructorArguments)
                {
                    if (argument.Value is TypeReference typeReference &&
                        IsDeletedLocalType(typeReference))
                        return true;
                }
            }
            
            if (attribute.HasProperties)
            {
                foreach (var property in attribute.Properties)
                {
                    if (property.Argument.Value is TypeReference typeReference &&
                        IsDeletedLocalType(typeReference))
                        return true;
                }
            }
            
            if (attribute.HasFields)
            {
                foreach (var field in attribute.Fields)
                {
                    if (field.Argument.Value is TypeReference typeReference &&
                        IsDeletedLocalType(typeReference))
                        return true;
                }
            }
            
            return false;
        }
        
        void Clean(ICustomAttributeProvider provider)
        {
            if (!provider.HasCustomAttributes)
                return;
            
            var dangling = provider.CustomAttributes.Where(IsDangling);
            
            foreach (var attribute in dangling)
                provider.CustomAttributes.Remove(attribute);
        }
        
        bool IsDeletedLocalType(TypeReference? typeReference)
        {
            if (typeReference is null)
                return false;
            
            while (typeReference is ArrayType arrayType)
                typeReference = arrayType.ElementType;
            
            while (typeReference is ByReferenceType byReferenceType)
                typeReference = byReferenceType.ElementType;
            
            while (typeReference is PointerType pointerType)
                typeReference = pointerType.ElementType;
            
            if (typeReference is GenericInstanceType instanceType)
                typeReference = instanceType.ElementType;
            
            if (typeReference is GenericParameter)
                return false;
            
            if (typeReference.Scope is not { } scope)
                return false;
            
            var isLocal = scope is ModuleDefinition || (
                scope is AssemblyNameReference assemblyNameReference &&
                string.Equals(assemblyNameReference.Name, module.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase));
            
            return isLocal && !survivingTypeNames.Contains(typeReference.FullName);
        }
    }
    
    private static void CleanType(
        TypeDefinition type,
        Action<ICustomAttributeProvider> clean)
    {
        clean(type);
        
        foreach (var field in type.Fields)
            clean(field);
        
        foreach (var property in type.Properties)
            clean(property);
        
        foreach (var @event in type.Events)
            clean(@event);
        
        foreach (var method in type.Methods)
        {
            clean(method);
            
            if (method.MethodReturnType is not null && method.MethodReturnType.HasCustomAttributes)
                clean(method.MethodReturnType);
            
            foreach (var parameter in method.Parameters)
                clean(parameter);
        }
        
        foreach (var nestedType in type.NestedTypes)
            CleanType(nestedType, clean);
    }
    
    private static void CollectUsedTypesFromAssembly(
        AssemblyDefinition assembly,
        HashSet<string> libraryNames,
        Dictionary<string, HashSet<string>> result)
    {
        foreach (var module in assembly.Modules)
        foreach (var type   in module  .Types)
            CollectUsedTypesFromType(type, libraryNames, result);
    }
    
    private static void CollectUsedTypesFromType(
        TypeDefinition typeDefinition,
        HashSet<string> libraryNames,
        Dictionary<string, HashSet<string>> result)
    {
        TryAdd(typeDefinition.BaseType, libraryNames, result);
        
        foreach (var @interface in typeDefinition.Interfaces)
            TryAdd(@interface.InterfaceType, libraryNames, result);
        
        foreach (var attribute in typeDefinition.CustomAttributes)
            TryAdd(attribute.AttributeType, libraryNames, result);
        
        foreach (var field in typeDefinition.Fields)
        {
            TryAdd(field.FieldType, libraryNames, result);
            
            foreach (var attribute in field.CustomAttributes)
                TryAdd(attribute.AttributeType, libraryNames, result);
        }
        
        foreach (var property in typeDefinition.Properties)
        {
            TryAdd(property.PropertyType, libraryNames, result);
            
            foreach (var attribute in property.CustomAttributes)
                TryAdd(attribute.AttributeType, libraryNames, result);
        }
        
        foreach (var @event in typeDefinition.Events)
        {
            TryAdd(@event.EventType, libraryNames, result);
            
            foreach (var attribute in @event.CustomAttributes)
                TryAdd(attribute.AttributeType, libraryNames, result);
        }
        
        foreach (var method in typeDefinition.Methods)
        {
            foreach (var attribute in method.CustomAttributes)
                TryAdd(attribute.AttributeType, libraryNames, result);
            
            TryAdd(method.ReturnType, libraryNames, result);
            
            foreach (var parameter in method.Parameters)
            {
                TryAdd(parameter.ParameterType, libraryNames, result);
                
                foreach (var attribute in parameter.CustomAttributes)
                    TryAdd(attribute.AttributeType, libraryNames, result);
            }
            
            if (!method.HasBody)
                continue;
            
            foreach (var local in method.Body.Variables)
                TryAdd(local.VariableType, libraryNames, result);
            
            foreach (var instruction in method.Body.Instructions)
            {
                // Order matters: more specific types must be checked before base types
                
                switch (instruction.Operand)
                {
                    case TypeReference typeReference:
                        TryAdd(typeReference, libraryNames, result);
                        break;
                    
                    case GenericInstanceMethod genericInstanceMethod:
                        TryAdd(genericInstanceMethod.DeclaringType, libraryNames, result);
                        TryAdd(genericInstanceMethod.ReturnType,    libraryNames, result);
                        foreach (var parameter in genericInstanceMethod.Parameters)
                            TryAdd(parameter.ParameterType, libraryNames, result);
                        // Generic type arguments — e.g. AddSingleton<IFoo, FooImpl>()
                        foreach (var argument in genericInstanceMethod.GenericArguments)
                            TryAdd(argument, libraryNames, result);
                        break;
                    
                    case MethodReference methodReference:
                        TryAdd(methodReference.DeclaringType, libraryNames, result);
                        TryAdd(methodReference.ReturnType,    libraryNames, result);
                        foreach (var parameter in methodReference.Parameters)
                            TryAdd(parameter.ParameterType, libraryNames, result);
                        break;
                    
                    case FieldReference fieldReference:
                        TryAdd(fieldReference.DeclaringType, libraryNames, result);
                        TryAdd(fieldReference.FieldType,     libraryNames, result);
                        break;
                    
                    case MemberReference memberReference:
                        TryAdd(memberReference.DeclaringType, libraryNames, result);
                        break;
                }
            }
        }
        
        foreach (var nested in typeDefinition.NestedTypes)
            CollectUsedTypesFromType(nested, libraryNames, result);
    }
    
    private static void ExpandInheritanceChain(
        Dictionary<string, TypeDefinition> libraryAllTypes,
        HashSet<string> usedTypeNames)
    {
        var changed = false;
        
        do
        {
            foreach (var typeName in usedTypeNames.ToArray())
            {
                if (!libraryAllTypes.TryGetValue(typeName, out var typeDefinition))
                    continue;
                
                if (typeDefinition.BaseType is not null)
                {
                    var baseName = typeDefinition.BaseType.FullName;
                    
                    if (libraryAllTypes.ContainsKey(baseName) &&
                        usedTypeNames.Add(baseName))
                        changed = true;
                }
                
                foreach (var @interface in typeDefinition.Interfaces)
                {
                    var interfaceName = @interface.InterfaceType.FullName;
                    
                    if (libraryAllTypes.ContainsKey(interfaceName) &&
                        usedTypeNames.Add(interfaceName))
                        changed = true;
                }
            }
        } while (changed);
    }
    
    /// <summary>
    /// Unwraps a TypeReference (arrays, generics, by-ref, pointers) to its
    /// root type and registers it if it belongs to one of the tracked libraries.
    /// </summary>
    private static void TryAdd(
        TypeReference? typeReference,
        HashSet<string> libraryNames,
        Dictionary<string, HashSet<string>> result)
    {
        if (typeReference is null)
            return;
        
        while (typeReference is ArrayType arrayType)
            typeReference = arrayType.ElementType;
        
        while (typeReference is ByReferenceType byReferenceType)
            typeReference = byReferenceType.ElementType;
        
        while (typeReference is PointerType pointerType)
            typeReference = pointerType.ElementType;
        
        switch (typeReference)
        {
            case GenericInstanceType genericInstanceType:
                TryAdd(genericInstanceType.ElementType, libraryNames, result);
                foreach (var arg in genericInstanceType.GenericArguments)
                    TryAdd(arg, libraryNames, result);
                return;
            
            case GenericParameter:
                return;
        }
        
        if (typeReference.Scope?.Name is not { Length: > 0 } scopeName)
            return;
        
        var normalizedScope = scopeName;
        
        if (normalizedScope.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            normalizedScope.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalizedScope = normalizedScope.Substring(0, normalizedScope.Length - 4);
        
        if (!libraryNames.Contains(normalizedScope))
            return;
        
        if (!result.TryGetValue(normalizedScope, out var set))
        {
            set = [];
            result[normalizedScope] = set;
        }
        
        set.Add(typeReference.FullName);
    }
}