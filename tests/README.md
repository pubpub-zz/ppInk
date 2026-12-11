# Compatibility smoke runner

`CompatibilityRunner.cs` starts ppInk on a dedicated thread with the requested .NET culture and checks startup localization, configuration values, and arrow-definition recovery. It has no NuGet dependencies and is intended for Windows with .NET Framework 4.8.

Build a test-only x64 ppInk binary with the existing `ppInkSmall` compilation symbol so the optional HTTP listener and recording integrations are not started:

```powershell
MSBuild.exe src\ppInk.csproj /nologo /p:Configuration=Release /p:Platform=x64 /p:DefineConstants=ppInkSmall /p:PostBuildEvent= /p:OutDir=C:\temp\ppInk-compat\bin\
```

Compile the runner with the .NET Framework C# compiler:

```powershell
csc.exe /nologo /target:exe /out:C:\temp\ppInk-compat\bin\CompatibilityRunner.exe /r:System.Windows.Forms.dll /r:System.Core.dll tests\CompatibilityRunner.cs
```

Copy the normal ppInk runtime files, configuration files, images, and language resources into a disposable test directory. Keep `CompatibilityRunner.exe` beside `ppInk.exe`, then run one isolated copy for each culture:

```powershell
CompatibilityRunner.exe ppInk.exe tr-TR report-tr-TR.txt
CompatibilityRunner.exe ppInk.exe en-US report-en-US.txt
CompatibilityRunner.exe ppInk.exe de-DE report-de-DE.txt
CompatibilityRunner.exe ppInk.exe az-Latn-AZ report-az-Latn-AZ.txt
```

The process exits with code `0` when its startup and arrow assertions pass. A nonzero exit code indicates a failed assertion or startup. The report records the loaded language, selected configuration values, and arrow recovery results.

Optional arguments after the report path can include `--save-config` to exercise `SaveOptions`, or image paths to pass to `ImageLister.LoadImage` and record the actual exception for missing or invalid image files. Use only disposable test directories: startup reads and may write INI files in the ppInk working folder.

This smoke runner does not automate mouse, tablet, pen, or other interactive UI testing.
