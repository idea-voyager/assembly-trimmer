# AssemblyTrimmer

A command-line tool that removes unused types from .NET library assemblies based on what a specific application actually references.

Useful in monorepo setups where multiple applications share common libraries, and each application only uses a subset of the types in those libraries.

## How it works

1. Loads the application assembly and all matching library assemblies
2. Scans the application IL to find all referenced types from the libraries
3. Expands the graph transitively — if a used type depends on another type within the libraries, that type is kept too
4. Preserves inheritance chains: if a derived type is used, its base classes and interfaces are kept
5. Preserves compiler-generated nested types (closures, iterators, async state machines) alongside their parent types
6. Removes everything else and writes the trimmed libraries in place

> `.exe` assemblies are scanned for type references but never rewritten — they may contain resources and bootstrapping logic not visible through IL analysis.

## Limitations

- Trimming is type-level only — if any method in a type is used, the entire type is kept
- Reflection by string (`Type.GetType("MyNamespace.MyClass")`) is invisible to static analysis — such types will be removed
- `typeof(T)` and generic type arguments (e.g. `AddSingleton<IFoo, FooImpl>()`) are handled correctly

## Requirements

- .NET Framework 4.8
- [Mono.Cecil](https://github.com/jbevain/cecil) (referenced via NuGet)
- [Costura.Fody](https://github.com/Fody/Costura) (referenced via NuGet)

## Installation

```bash
git clone https://github.com/idea-voyager/assembly-trimmer
cd assembly-trimmer\src
dotnet build -c Release
```

Place the compiled `AssemblyTrimmer.exe` somewhere accessible, e.g. a `tools/` folder in your repo.

## Usage

```
AssemblyTrimmer <app.dll> --prefix <Prefix> [--prefix <Prefix2>] [options]
```

### Arguments

| Argument | Description |
|---|---|
| `app.dll` | Path to the application assembly (the consumer) |
| `--prefix <Prefix>` | Assembly name prefix identifying libraries to trim. All matching `.dll` and `.exe` files in the same output directory will be processed. Can be repeated. |

### Options

| Option | Description |
|---|---|
| `--dry-run` | Print what would be removed without writing any files |
| `--verbose` | Also print types that are kept |
| `--help` | Show help |

### Examples

```bash
# Preview what would be removed
AssemblyTrimmer MyApp.dll --prefix MyCompany.Shared --dry-run --verbose
AssemblyTrimmer MyApp.dll -p MyCompany.Shared -d -v

# Trim with a single prefix
AssemblyTrimmer MyApp.dll --prefix MyCompany.Shared
AssemblyTrimmer MyApp.dll -p MyCompany.Shared

# Trim with multiple prefixes
AssemblyTrimmer MyApp.dll --prefix MyCompany.Shared --prefix MyCompany.Core
AssemblyTrimmer MyApp.dll -p MyCompany.Shared -p MyCompany.Core
```

### Output

```
Application : MyApp.dll
Output dir  : C:\build\MyApp\bin\Release
Prefixes    : MyCompany.Shared
Libraries   : 2
            + MyCompany.Shared.Core.dll
            + MyCompany.Shared.UI.WPF.exe

┌─ MyCompany.Shared.Core.dll
│  Total types : 84
│  Keep        : 21
│  Remove      : 63
│  REMOVING:
│    - MyCompany.Shared.Core.Services.SomeUnusedService
│    - MyCompany.Shared.Core.Utils.SomeUnusedHelper
│    ...
└──────────────────────────────────────────

[OK] MyCompany.Shared.Core.dll — trimmed and saved.
     Backup: MyCompany.Shared.Core.dll.bak
```

A `.bak` backup of the original file is written alongside each trimmed assembly.

## MSBuild integration

To run the trimmer automatically after each build, add a target to the application's `.csproj`:

```xml
<PropertyGroup>
  <TrimmerPath>$(SolutionDir)tools\AssemblyTrimmer.exe</TrimmerPath>
</PropertyGroup>

<Target Name="TrimLibraries" AfterTargets="Build"
        Condition="Exists('$(TargetDir)MyCompany.Shared.Core.dll')">
  <Exec Command="&quot;$(TrimmerPath)&quot; &quot;$(TargetPath)&quot; --prefix MyCompany.Shared"
        ConsoleToMSBuild="true" />
</Target>
```

## Safety

Before deploying, verify the trimmed assembly works correctly. If the application fails with a `TypeLoadException`, run with `--dry-run --verbose` to inspect which types are being kept and removed. Common causes of unexpected removals:

- Types instantiated via reflection by string name
- Types referenced only from XAML (use `--prefix` to exclude XAML-heavy assemblies from trimming)
- Types used only in configuration files or external metadata
