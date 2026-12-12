# Library target frameworks

## Boundaries and plan

TraceEvent reads ETW and EventPipe data and uses FastSerialization to persist processed
traces. MemoryGraph uses FastSerialization and Utilities for graph storage. SymbolsAuth
handles credentials for symbol downloads. These libraries have no new wire formats or
public API contracts in this change. Their .NET Standard 2.0 builds remain available
for PerfView and other .NET Framework consumers. TraceEvent and SymbolsAuth are also
published via custom nuspec files; selecting a different library asset must select its
matching dependency group. TraceEvent's native Windows binaries and COM interop files
remain shared across targets through its existing package props.

The SDK's built-in multi-targeting and NuGet framework selection avoid introducing a
new runtime dependency or a custom loader. Targeting alone does not guarantee a faster
parser: .NET Framework consumers still need the compatibility dependencies, and a
consumer's runtime controls JIT behavior. TraceEvent drops its HashCode compatibility
package for the two newer targets, but keeps packages required by the code and its
security updates. The newer builds can use runtime-provided span types. No benchmark
claims are made here.

PerfView.exe remains on .NET Framework 4.6.2. It is a Windows desktop application
with framework-specific embedded dependencies, native tooling, plug-ins and packaging;
a .NET Windows desktop port requires separate compatibility and deployment testing.
MemoryGraph still uses the compatible Utilities build. Failures in packaging or asset
selection can affect all consumers, so CI checks the generated package layout and the
unit tests verify framework selection for both old and modern project references.
The nuspec files are maintained explicitly: keep their files and dependency groups in
sync with project references and centrally managed package versions.

.NET 8 reached end of support in November 2026. The net8.0 library asset is retained
for compatibility as requested; applications should run on a supported runtime such
as .NET 10 and will select that compatible asset.

## Verification

On a Windows development machine with the SDK from `global.json`, Visual Studio build
tools, and access to the repository NuGet feed:

```powershell
msbuild PerfView.sln /t:Restore /m /p:Configuration=Debug
msbuild PerfView.sln /m /p:Configuration=Debug
python eng/verify-multitarget-packages.py src/TraceEvent/bin/Debug src/SymbolsAuth/bin/Debug
dotnet test src/FastSerialization.Tests/FastSerialization.Tests.csproj -c Debug -f net462
dotnet test src/FastSerialization.Tests/FastSerialization.Tests.csproj -c Debug -f net10.0
dotnet test src/TraceEvent/TraceEvent.Tests/TraceEvent.Tests.csproj -c Debug -f net462
dotnet test src/TraceEvent/TraceEvent.Tests/TraceEvent.Tests.csproj -c Debug -f net10.0
dotnet test src/SymbolsAuth.Tests/SymbolsAuth.Tests.csproj -c Debug -f net462
dotnet test src/SymbolsAuth.Tests/SymbolsAuth.Tests.csproj -c Debug -f net10.0
```

The solution build compiles each library for all three targets, including
netstandard2.1; the test commands execute on .NET Framework and .NET 10. The package
check validates the built archives, not a downstream NuGet restore. For release
validation, also restore and run representative applications against the generated
packages, including a .NET Standard 2.1 consumer and Windows native symbol/ETW paths.
Tests use Debug because the repository relies on assertions. Follow the repository's
coding standards and run `dotnet format PerfView.sln --verify-no-changes` where the
full solution's Windows build dependencies are installed.
