# Building SetupHelper

From the repository root, restore the .NET Framework reference-assembly package and build the helper:

```powershell
nuget restore setup\SetupHelper.csproj -PackagesDirectory packages
MSBuild.exe setup\SetupHelper.csproj /t:Rebuild /p:Configuration=Release /p:Platform=x64
```

The project writes `ppInk\SetupHelper.exe`. Include that executable beside `ppInk\Setup.cmd` in a portable release package. The helper targets .NET Framework 4.8 and uses only framework libraries and Windows APIs; the reference-assembly NuGet package is needed at build time, not at runtime.
