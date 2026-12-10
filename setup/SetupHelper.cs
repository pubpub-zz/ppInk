using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal static class SetupHelper
{
    private const string ManifestName = ".ppInk.setup.manifest";
    private const string ManifestHeader = "PPINK-SETUP-MANIFEST-V2";
    private const int WmClose = 0x0010;
    private const int ProcessCloseTimeoutMs = 10000;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] ProtectedSettings = { "config.ini", "config_default.ini", "hotkeys.ini", "pens.ini" };

    private sealed class Manifest
    {
        public readonly Dictionary<string, string> Files = new Dictionary<string, string>(PathComparer);
        public readonly HashSet<string> Directories = new HashSet<string>(PathComparer);
        public string ShortcutName;
        public string ShortcutHash;
        public string SourceHash;
    }

    private sealed class FileChange
    {
        public string Destination;
        public string Backup;
        public string WrittenHash;
        public bool Existed;
    }

    private sealed class SetupFailure : Exception
    {
        public SetupFailure(string message) : base(message) { }
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private static int Main(string[] args)
    {
        if (args.Length < 2 || args.Length > 3)
        {
            Console.Error.WriteLine("Setup could not start because a required argument is missing.");
            return 2;
        }

        try
        {
            string action = args[0];
            string source = NormalizeDirectory(args[1]);

            if (string.Equals(action, "validate-temp", StringComparison.OrdinalIgnoreCase))
            {
                ValidateSource(source);
                ValidateTemporaryPath();
                Console.WriteLine("The current user's temporary folder is safe.");
                return 0;
            }

            if (string.Equals(action, "validate-temp-helper", StringComparison.OrdinalIgnoreCase))
            {
                ValidateTemporaryHelperLocation();
                Console.WriteLine("The temporary setup helper location is safe.");
                return 0;
            }

            string appData = Environment.GetEnvironmentVariable("APPDATA");
            string installRoot = GetInstallRoot(appData);

            if (string.Equals(action, "install", StringComparison.OrdinalIgnoreCase))
            {
                Install(source, installRoot, appData);
                Console.WriteLine("Installation completed.");
                return 0;
            }

            if (string.Equals(action, "install-and-run", StringComparison.OrdinalIgnoreCase))
            {
                Install(source, installRoot, appData);
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(installRoot, "ppInk.exe"),
                    WorkingDirectory = installRoot,
                    UseShellExecute = true
                });
                Console.WriteLine("Installation completed. ppInk is running.");
                return 0;
            }

            if (string.Equals(action, "uninstall", StringComparison.OrdinalIgnoreCase))
            {
                bool invokedFromInstall = PathsEqual(source, installRoot);
                bool selfRemovalPending;
                bool settingsRemoved = Uninstall(installRoot, appData, invokedFromInstall, out selfRemovalPending);
                Console.WriteLine("Uninstallation completed. User settings were " + (settingsRemoved ? "removed by request." : "kept."));
                return selfRemovalPending ? 10 : 0;
            }

            if (string.Equals(action, "finish-uninstall", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length != 2)
                    throw new SetupFailure("The final uninstall step received invalid arguments.");
                if (!PathsEqual(source, installRoot))
                    throw new SetupFailure("The final uninstall step can only run from the ppInk installation folder.");
                FinishUninstall(installRoot);
                Console.WriteLine("Uninstallation final cleanup completed.");
                return 0;
            }

            if (string.Equals(action, "finish-uninstall-delayed", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length != 3 || !PathsEqual(source, installRoot))
                    throw new SetupFailure("The delayed final uninstall step received invalid arguments or an invalid installation folder.");
                FinishUninstallDelayed(installRoot, args[2]);
                Console.WriteLine("Uninstallation final cleanup completed.");
                return 0;
            }

            if (string.Equals(action, "schedule-finish-uninstall", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length != 2)
                    throw new SetupFailure("The final uninstall step received invalid arguments.");
                if (!PathsEqual(source, installRoot))
                    throw new SetupFailure("The final uninstall step can only be scheduled from the ppInk installation folder.");
                ValidateTemporaryHelperLocation();
                ScheduleFinalUninstall(installRoot);
                Console.WriteLine("Final cleanup was safely scheduled.");
                return 0;
            }

            Console.Error.WriteLine("Setup received an unsupported option.");
            return 2;
        }
        catch (SetupFailure ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Setup stopped safely after an unexpected " + ex.GetType().Name + ". No system settings were changed.");
            return 1;
        }
    }

    private static string GetInstallRoot(string appData)
    {
        if (string.IsNullOrWhiteSpace(appData))
            throw new SetupFailure("The current user's AppData path is empty. No files were changed.");

        string appDataPath = NormalizeDirectory(appData);
        if (!Directory.Exists(appDataPath) || IsReparsePoint(appDataPath))
            throw new SetupFailure("The current user's AppData folder is unavailable or is a reparse point. No files were changed.");
        EnsureNoReparseOnAbsolutePathChain(appDataPath);

        string root = NormalizeDirectory(Path.Combine(appDataPath, "ppInk"));
        if (PathsEqual(root, appDataPath) || !string.Equals(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)), "ppInk", StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("The installation path is invalid. No files were changed.");

        if (File.Exists(root))
            throw new SetupFailure("A file already occupies the ppInk installation path. No files were changed.");
        if (Directory.Exists(root) && IsReparsePoint(root))
            throw new SetupFailure("The ppInk installation folder is a reparse point. Setup stopped to protect other data.");

        return root;
    }

    private static void Install(string source, string installRoot, string appData)
    {
        ValidateSource(source);
        bool sameFolder = PathsEqual(source, installRoot);
        if (!sameFolder && (IsPathWithin(source, installRoot) || IsPathWithin(installRoot, source)))
            throw new SetupFailure("The setup source and installation folders overlap. Choose the portable distribution folder and try again.");

        string manifestPath = Path.Combine(installRoot, ManifestName);
        Manifest previous = ReadManifestIfPresent(installRoot, manifestPath);
        List<string> sourceFiles = EnumerateSourceFiles(source).Where(path => !ShouldExcludeFromPackage(path)).ToList();
        foreach (string sourceFile in sourceFiles)
        {
            string relative = GetRelativePath(source, sourceFile);
            ValidateRelativePath(relative, false);
            string destination = Path.Combine(installRoot, relative);
            EnsureNoReparseOnPath(installRoot, relative, false);
            if (File.Exists(destination) && IsReparsePoint(destination))
                throw new SetupFailure("A destination file is a reparse point. Setup stopped before changing files.");
        }

        string programs = NormalizeDirectory(Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs"));
        EnsureNoReparseOnAbsolutePathChain(programs);
        EnsureNoReparseOnPath(appData, Path.Combine("Microsoft", "Windows", "Start Menu", "Programs"), false);
        string setupExe = Path.Combine(installRoot, "ppInk.exe");
        string selectedLink = SelectShortcutPath(programs, previous);
        if (File.Exists(selectedLink) && IsReparsePoint(selectedLink))
            throw new SetupFailure("The Start Menu shortcut target is a reparse point. Setup stopped before changing files.");

        CloseInstalledInstanceIfRunning(setupExe);

        string tempRoot = CreateTemporaryWorkspace();
        var changes = new List<FileChange>();
        var updated = CloneManifest(previous);
        var previousDirectories = new HashSet<string>(updated.Directories, PathComparer);
        bool rootCreated = !Directory.Exists(installRoot);

        try
        {
            if (rootCreated)
            {
                Directory.CreateDirectory(installRoot);
                updated.Directories.Add(".");
            }

            foreach (string sourceFile in sourceFiles)
            {
                string relative = GetRelativePath(source, sourceFile);
                string destination = Path.Combine(installRoot, relative);
                EnsureParentDirectories(installRoot, relative, updated.Directories);

                if (sameFolder)
                    continue;

                bool protectedSetting = IsProtectedSetting(relative);
                if (File.Exists(destination))
                {
                    if (protectedSetting)
                        continue;

                    string oldHash;
                    if (!updated.Files.TryGetValue(relative, out oldHash) || !string.Equals(HashFile(destination), oldHash, StringComparison.Ordinal))
                        continue;
                }
                else if (protectedSetting)
                {
                    CopyFileWithRollback(sourceFile, destination, tempRoot, changes);
                    continue;
                }

                CopyFileWithRollback(sourceFile, destination, tempRoot, changes);
                updated.Files[relative] = HashFile(destination);
            }

            EnsureDirectoryChain(programs, appData);
            string linkName = Path.GetFileName(selectedLink);
            string shortcutTemp = Path.Combine(tempRoot, "ppInk-shortcut.lnk");
            CreateShortcut(shortcutTemp, setupExe, installRoot);
            string shortcutHash = HashFile(shortcutTemp);
            bool canReplaceShortcut = File.Exists(selectedLink) &&
                updated.ShortcutName != null &&
                string.Equals(linkName, updated.ShortcutName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(HashFile(selectedLink), updated.ShortcutHash, StringComparison.Ordinal);

            if (File.Exists(selectedLink) && !canReplaceShortcut)
                throw new SetupFailure("A Start Menu shortcut with the selected name appeared during setup. No user shortcut was overwritten.");

            CopyFileWithRollback(shortcutTemp, selectedLink, tempRoot, changes);
            updated.ShortcutName = linkName;
            updated.ShortcutHash = HashFile(selectedLink);

            WriteManifestAtomically(manifestPath, updated, tempRoot);
            Console.WriteLine("The Start Menu shortcut was created for the current user.");
        }
        catch
        {
            RollBack(changes);
            RemoveOwnedEmptyDirectories(installRoot, updated.Directories.Except(previousDirectories, PathComparer));
            if (rootCreated)
                TryDeleteEmptyDirectory(installRoot);
            throw;
        }
        finally
        {
            TryDeleteTemporaryWorkspace(tempRoot);
        }
    }

    private static bool Uninstall(string installRoot, string appData, bool invokedFromInstall, out bool selfRemovalPending)
    {
        selfRemovalPending = false;
        if (!Directory.Exists(installRoot) || IsReparsePoint(installRoot))
            throw new SetupFailure("The ppInk installation folder is missing or unsafe. No files were removed.");

        string manifestPath = Path.Combine(installRoot, ManifestName);
        Manifest manifest = ReadManifestIfPresent(installRoot, manifestPath);
        if (!File.Exists(manifestPath) || manifest == null)
            throw new SetupFailure("The installation manifest is missing or invalid. Uninstallation stopped without removing files.");

        string programs = NormalizeDirectory(Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs"));
        EnsureNoReparseOnAbsolutePathChain(programs);
        foreach (string relative in manifest.Files.Keys)
        {
            EnsureNoReparseOnPath(installRoot, relative, false);
            string path = Path.Combine(installRoot, relative);
            if (File.Exists(path) && IsReparsePoint(path))
                throw new SetupFailure("A manifest file is a reparse point. Uninstallation stopped without removing files.");
        }
        foreach (string relative in manifest.Directories.Where(path => path != "."))
            EnsureNoReparseOnPath(installRoot, relative, false);
        string shortcutPath = manifest.ShortcutName == null ? null : Path.Combine(programs, manifest.ShortcutName);
        if (shortcutPath != null && File.Exists(shortcutPath) && IsReparsePoint(shortcutPath))
            throw new SetupFailure("The Start Menu shortcut is a reparse point. Uninstallation stopped without removing files.");

        bool removeSettings = AskToRemoveSettings(installRoot);
        if (removeSettings)
        {
            foreach (string setting in ProtectedSettings)
            {
                string path = Path.Combine(installRoot, setting);
                if ((File.Exists(path) || Directory.Exists(path)) && IsReparsePoint(path))
                    throw new SetupFailure("A settings path is a reparse point. Uninstallation stopped before removing files.");
            }
        }
        string setupPath = Path.Combine(installRoot, "Setup.cmd");
        string setupHash = null;
        bool setupCanRemoveItself = invokedFromInstall && manifest.Files.TryGetValue("Setup.cmd", out setupHash) &&
            File.Exists(setupPath) && !IsReparsePoint(setupPath) &&
            string.Equals(HashFile(setupPath), setupHash, StringComparison.Ordinal);
        CloseInstalledInstanceIfRunning(Path.Combine(installRoot, "ppInk.exe"));

        foreach (KeyValuePair<string, string> item in manifest.Files.OrderByDescending(pair => pair.Key.Length))
        {
            if (setupCanRemoveItself && string.Equals(item.Key, "Setup.cmd", StringComparison.OrdinalIgnoreCase))
                continue;
            string path = Path.Combine(installRoot, item.Key);
            if (!File.Exists(path))
                continue;
            if (IsReparsePoint(path))
                throw new SetupFailure("A manifest file became a reparse point. Uninstallation stopped safely.");
            if (!string.Equals(HashFile(path), item.Value, StringComparison.Ordinal))
            {
                Console.WriteLine("Preserved a file that was changed after installation: " + item.Key);
                continue;
            }
            File.Delete(path);
        }

        if (shortcutPath != null && File.Exists(shortcutPath))
        {
            if (string.Equals(HashFile(shortcutPath), manifest.ShortcutHash, StringComparison.Ordinal))
                File.Delete(shortcutPath);
            else
                Console.WriteLine("Preserved a Start Menu shortcut that was changed after installation.");
        }

        if (removeSettings)
        {
            foreach (string setting in ProtectedSettings)
            {
                string path = Path.Combine(installRoot, setting);
                if (File.Exists(path) && !IsReparsePoint(path))
                    File.Delete(path);
            }
        }

        if (setupCanRemoveItself && File.Exists(setupPath) && !IsReparsePoint(setupPath) &&
            string.Equals(HashFile(setupPath), setupHash, StringComparison.Ordinal))
        {
            RemoveOwnedEmptyDirectories(installRoot, manifest.Directories.Where(path => path != "."));
            Console.WriteLine("Setup.cmd will be removed after this window closes.");
            selfRemovalPending = true;
            return removeSettings;
        }
        if (invokedFromInstall)
            Console.WriteLine("Setup.cmd was changed after installation and was preserved.");

        if (IsReparsePoint(manifestPath) || !string.Equals(HashFile(manifestPath), manifest.SourceHash, StringComparison.Ordinal))
            throw new SetupFailure("The installation manifest changed during uninstallation. It was preserved for a safe retry.");
        File.Delete(manifestPath);
        RemoveOwnedEmptyDirectories(installRoot, manifest.Directories);
        return removeSettings;
    }

    private static void FinishUninstall(string installRoot)
    {
        if (IsPathWithin(Environment.CurrentDirectory, installRoot))
            throw new SetupFailure("The current folder is still inside the ppInk installation. The final cleanup was stopped safely.");
        string manifestPath = Path.Combine(installRoot, ManifestName);
        Manifest manifest = ReadManifestIfPresent(installRoot, manifestPath);
        if (!File.Exists(manifestPath) || manifest == null || File.Exists(Path.Combine(installRoot, "Setup.cmd")))
            throw new SetupFailure("The installation manifest or Setup.cmd state is invalid. The installation folder was preserved.");
        if (IsReparsePoint(manifestPath) || !string.Equals(HashFile(manifestPath), manifest.SourceHash, StringComparison.Ordinal))
            throw new SetupFailure("The installation manifest changed during uninstallation. It was preserved for a safe retry.");
        File.Delete(manifestPath);
        RemoveOwnedEmptyDirectories(installRoot, manifest.Directories);
    }

    private static void FinishUninstallDelayed(string installRoot, string expectedSetupHash)
    {
        if (!IsHash(expectedSetupHash))
            throw new SetupFailure("The delayed final uninstall step received an invalid file hash.");

        System.Threading.Thread.Sleep(2000);
        if (!Directory.Exists(installRoot) || IsReparsePoint(installRoot))
            throw new SetupFailure("The installation folder is unavailable or unsafe. Final cleanup was stopped.");

        string manifestPath = Path.Combine(installRoot, ManifestName);
        Manifest manifest = ReadManifestIfPresent(installRoot, manifestPath);
        string manifestSetupHash;
        string setupPath = Path.Combine(installRoot, "Setup.cmd");
        if (!File.Exists(manifestPath) || manifest == null ||
            !manifest.Files.TryGetValue("Setup.cmd", out manifestSetupHash) ||
            !string.Equals(manifestSetupHash, expectedSetupHash, StringComparison.Ordinal) ||
            !File.Exists(setupPath) || IsReparsePoint(setupPath) ||
            !string.Equals(HashFile(setupPath), expectedSetupHash, StringComparison.Ordinal) ||
            IsReparsePoint(manifestPath) || !string.Equals(HashFile(manifestPath), manifest.SourceHash, StringComparison.Ordinal))
            throw new SetupFailure("The installed Setup.cmd or manifest changed before final cleanup. The installation folder was preserved.");

        File.Delete(setupPath);
        if (File.Exists(setupPath))
            throw new SetupFailure("Setup.cmd could not be removed safely. The installation manifest was preserved.");

        FinishUninstall(installRoot);
    }

    private static void ValidateTemporaryHelperLocation()
    {
        string tempRoot = ValidateTemporaryPath();

        string helperPath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        if (!IsPathWithin(helperPath, tempRoot) || !File.Exists(helperPath) || IsReparsePoint(helperPath))
            throw new SetupFailure("The temporary setup helper is outside the current user's temporary folder.");
        ValidateCommandPath(helperPath);
    }

    private static string ValidateTemporaryPath()
    {
        string tempRoot = NormalizeDirectory(Path.GetTempPath());
        if (!Directory.Exists(tempRoot) || IsReparsePoint(tempRoot))
            throw new SetupFailure("The current user's temporary folder is unavailable or unsafe.");
        EnsureNoReparseOnAbsolutePathChain(tempRoot);
        ValidateCommandPath(tempRoot);
        return tempRoot;
    }

    private static void ScheduleFinalUninstall(string installRoot)
    {
        string manifestPath = Path.Combine(installRoot, ManifestName);
        Manifest manifest = ReadManifestIfPresent(installRoot, manifestPath);
        string setupPath = Path.Combine(installRoot, "Setup.cmd");
        string setupHash;
        if (!File.Exists(manifestPath) || manifest == null ||
            !manifest.Files.TryGetValue("Setup.cmd", out setupHash) ||
            !File.Exists(setupPath) || IsReparsePoint(setupPath) ||
            !string.Equals(HashFile(setupPath), setupHash, StringComparison.Ordinal))
            throw new SetupFailure("The installed Setup.cmd or manifest no longer matches the installation. Final cleanup was not started.");

        string helperPath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        string tempRoot = NormalizeDirectory(Path.GetTempPath());
        ValidateCommandPath(installRoot);
        ValidateCommandPath(helperPath);
        ValidateCommandPath(tempRoot);

        string workerPath = Path.Combine(tempRoot, "ppInkCleanup_" + Guid.NewGuid().ToString("N") + ".cmd");
        const string worker = "@echo off\r\n" +
            "setlocal DisableDelayedExpansion\r\n" +
            "if not exist \"%PPINK_TEMP_HELPER%\" exit /b 1\r\n" +
            "if not defined PPINK_SETUP_HASH exit /b 1\r\n" +
            "\"%PPINK_TEMP_HELPER%\" finish-uninstall-delayed \"%PPINK_INSTALL_ROOT%\" \"%PPINK_SETUP_HASH%\"\r\n" +
            "set \"PPINK_RESULT=%ERRORLEVEL%\"\r\n" +
            "del /q \"%PPINK_TEMP_HELPER%\" >nul 2>&1\r\n" +
            "del /q \"%~f0\" >nul 2>&1\r\n" +
            "exit /b %PPINK_RESULT%\r\n";

        try
        {
            using (var stream = new FileStream(workerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(worker);

            string commandProcessor = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            if (!File.Exists(commandProcessor) || IsReparsePoint(commandProcessor))
                throw new SetupFailure("The Windows command processor is unavailable. Final cleanup was not started.");

            var start = new ProcessStartInfo
            {
                FileName = commandProcessor,
                Arguments = "/d /c \"\"" + workerPath + "\"\"",
                WorkingDirectory = tempRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.EnvironmentVariables["PPINK_INSTALL_ROOT"] = installRoot.TrimEnd(Path.DirectorySeparatorChar);
            start.EnvironmentVariables["PPINK_TEMP_HELPER"] = helperPath;
            start.EnvironmentVariables["PPINK_SETUP_HASH"] = setupHash;
            using (Process process = Process.Start(start))
            {
                if (process == null)
                    throw new SetupFailure("Windows could not start the final cleanup process.");
            }
        }
        catch
        {
            try { if (File.Exists(workerPath) && !IsReparsePoint(workerPath)) File.Delete(workerPath); } catch { }
            throw;
        }
    }

    private static void ValidateCommandPath(string path)
    {
        const string commandCharacters = "&|<>()^%!\"";
        if (path.IndexOfAny(commandCharacters.ToCharArray()) >= 0 || path.IndexOf('\0') >= 0)
            throw new SetupFailure("A path contains characters that cannot be passed safely to the cleanup process.");
    }

    private static bool AskToRemoveSettings(string installRoot)
    {
        bool hasSettings = ProtectedSettings.Any(name => File.Exists(Path.Combine(installRoot, name)));
        if (!hasSettings)
            return false;
        Console.Write("Delete ppInk settings files in the installation folder? [y/N]: ");
        string answer = Console.ReadLine();
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static void CloseInstalledInstanceIfRunning(string executablePath)
    {
        string expected = Path.GetFullPath(executablePath);
        foreach (Process process in Process.GetProcessesByName("ppInk"))
        {
            using (process)
            {
                string actual;
                try
                {
                    actual = Path.GetFullPath(process.MainModule.FileName);
                }
                catch
                {
                    continue;
                }

                if (!PathsEqual(actual, expected))
                    continue;

                int processId = process.Id;
                SendCloseToProcessWindows(processId);
                try { process.CloseMainWindow(); } catch { }

                var timer = Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < ProcessCloseTimeoutMs)
                {
                    try
                    {
                        if (process.HasExited)
                            break;
                        process.WaitForExit(250);
                    }
                    catch
                    {
                        break;
                    }
                }

                try
                {
                    if (!process.HasExited)
                        throw new SetupFailure("The installed ppInk instance did not close. Close it manually and run Setup again.");
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static void SendCloseToProcessWindows(int processId)
    {
        EnumWindowsProc callback = delegate(IntPtr window, IntPtr parameter)
        {
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner == (uint)processId)
                PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
    }

    private static string SelectShortcutPath(string programs, Manifest previous)
    {
        string[] candidates = { "ppInk.lnk", "ppInk (Current User).lnk" };
        if (previous.ShortcutName != null)
        {
            string previousPath = Path.Combine(programs, previous.ShortcutName);
            if ((File.Exists(previousPath) || Directory.Exists(previousPath)) && IsReparsePoint(previousPath))
                throw new SetupFailure("The existing Start Menu shortcut is a reparse point. Setup stopped before reading it.");
            if (Directory.Exists(previousPath))
                throw new SetupFailure("A folder occupies the existing Start Menu shortcut path. Setup stopped without changing it.");
            if (!File.Exists(previousPath) || string.Equals(HashFile(previousPath), previous.ShortcutHash, StringComparison.Ordinal))
                return previousPath;
        }

        foreach (string candidate in candidates)
        {
            string path = Path.Combine(programs, candidate);
            if (Directory.Exists(path))
                continue;
            if (!File.Exists(path))
                return path;
        }

        throw new SetupFailure("Both ppInk Start Menu shortcut names are already in use. Existing shortcuts were left unchanged.");
    }

    private static void CreateShortcut(string shortcutPath, string executable, string workingDirectory)
    {
        Type shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null)
            throw new SetupFailure("Windows Script Host shortcut support is unavailable. No shortcut was created.");

        object shell = null;
        object shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { executable });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { executable + ",0" });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "ppInk desktop annotation" });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void CopyFileWithRollback(string source, string destination, string tempRoot, List<FileChange> changes)
    {
        EnsureNoReparseOnAbsolutePathChain(Path.GetDirectoryName(destination));
        string directory = Path.GetDirectoryName(destination);
        Directory.CreateDirectory(directory);
        string stage = Path.Combine(directory, ".ppInk-setup-" + Guid.NewGuid().ToString("N") + Path.GetExtension(destination));
        string backup = null;
        bool existed = File.Exists(destination);

        if (existed)
        {
            if (IsReparsePoint(destination))
                throw new SetupFailure("A destination file is a reparse point. Setup stopped before replacing it.");
            backup = Path.Combine(tempRoot, Guid.NewGuid().ToString("N") + ".backup");
            File.Copy(destination, backup, false);
        }

        var change = new FileChange { Destination = destination, Backup = backup, WrittenHash = HashFile(source), Existed = existed };
        try
        {
            File.Copy(source, stage, false);
            if (existed)
                File.Replace(stage, destination, null);
            else
                File.Move(stage, destination);
            changes.Add(change);
        }
        finally
        {
            if (File.Exists(stage)) File.Delete(stage);
        }
    }

    private static void RollBack(List<FileChange> changes)
    {
        for (int i = changes.Count - 1; i >= 0; i--)
        {
            FileChange change = changes[i];
            try
            {
                if (!File.Exists(change.Destination) || IsReparsePoint(change.Destination) ||
                    !string.Equals(HashFile(change.Destination), change.WrittenHash, StringComparison.Ordinal))
                    continue;
                EnsureNoReparseOnAbsolutePathChain(Path.GetDirectoryName(change.Destination));
                if (change.Existed && File.Exists(change.Backup))
                    File.Copy(change.Backup, change.Destination, true);
                else if (!change.Existed)
                    File.Delete(change.Destination);
            }
            catch { }
        }
    }

    private static void WriteManifestAtomically(string path, Manifest manifest, string tempRoot)
    {
        string temp = Path.Combine(tempRoot, "manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllLines(temp, SerializeManifest(manifest), new UTF8Encoding(false));
        if (File.Exists(path))
        {
            if (IsReparsePoint(path))
                throw new SetupFailure("The installation manifest is a reparse point. Setup stopped without replacing it.");
            File.Replace(temp, path, null);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    private static Manifest ReadManifestIfPresent(string installRoot, string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return new Manifest();
        if (!File.Exists(path) || IsReparsePoint(path))
            throw new SetupFailure("The installation manifest is not a regular file. Setup stopped without changing files.");

        if (new FileInfo(path).Length > 1024 * 1024)
            throw new SetupFailure("The installation manifest is too large. Setup stopped without changing files.");
        string[] lines = File.ReadAllLines(path, Encoding.UTF8);
        if (lines.Length < 2 || !string.Equals(lines[0], ManifestHeader, StringComparison.Ordinal))
            throw new SetupFailure("The installation manifest is invalid. Setup stopped without changing files.");
        if (lines.Length > 20000)
            throw new SetupFailure("The installation manifest is too large. Setup stopped without changing files.");

        string[] checksumFields = lines[lines.Length - 1].Split('|');
        string[] manifestLines = lines.Take(lines.Length - 1).ToArray();
        if (checksumFields.Length != 2 || !string.Equals(checksumFields[0], "CHECKSUM", StringComparison.Ordinal) ||
            !IsHash(checksumFields[1]) || !string.Equals(checksumFields[1], HashText(string.Join("\n", manifestLines) + "\n"), StringComparison.Ordinal))
            throw new SetupFailure("The installation manifest checksum is invalid. No files were removed.");

        var manifest = new Manifest();
        manifest.SourceHash = HashFile(path);
        for (int i = 1; i < lines.Length - 1; i++)
        {
            if (lines[i].Length == 0) continue;
            string[] fields = lines[i].Split('|');
            if (fields.Length == 3 && string.Equals(fields[0], "FILE", StringComparison.Ordinal))
            {
                ValidateRelativePath(fields[1], false);
                if (IsProtectedSetting(fields[1]) || IsPersonalFile(fields[1]) ||
                    string.Equals(fields[1], ManifestName, StringComparison.OrdinalIgnoreCase) ||
                    !IsHash(fields[2]) || manifest.Files.ContainsKey(fields[1]))
                    throw new SetupFailure("The installation manifest contains an unsafe or duplicate file entry. No files were removed.");
                manifest.Files.Add(fields[1], fields[2]);
            }
            else if (fields.Length == 2 && string.Equals(fields[0], "DIR", StringComparison.Ordinal))
            {
                ValidateRelativePath(fields[1], true);
                if (!manifest.Directories.Add(fields[1]))
                    throw new SetupFailure("The installation manifest contains a duplicate directory entry. No files were removed.");
            }
            else if (fields.Length == 3 && string.Equals(fields[0], "LINK", StringComparison.Ordinal))
            {
                if (manifest.ShortcutName != null || !IsAllowedShortcutName(fields[1]) || !IsHash(fields[2]))
                    throw new SetupFailure("The installation manifest contains an unsafe shortcut entry. No files were removed.");
                manifest.ShortcutName = fields[1];
                manifest.ShortcutHash = fields[2];
            }
            else
            {
                throw new SetupFailure("The installation manifest contains an invalid entry. No files were removed.");
            }
        }

        foreach (string relative in manifest.Files.Keys)
            EnsureNoReparseOnPath(installRoot, relative, false);
        return manifest;
    }

    private static IEnumerable<string> SerializeManifest(Manifest manifest)
    {
        var lines = new List<string> { ManifestHeader };
        foreach (string directory in manifest.Directories.OrderBy(value => value, PathComparer))
            lines.Add("DIR|" + directory);
        foreach (KeyValuePair<string, string> file in manifest.Files.OrderBy(pair => pair.Key, PathComparer))
            lines.Add("FILE|" + file.Key + "|" + file.Value);
        if (manifest.ShortcutName != null)
            lines.Add("LINK|" + manifest.ShortcutName + "|" + manifest.ShortcutHash);
        // The checksum detects accidental changes; per-file hashes identify files still owned by Setup.
        lines.Add("CHECKSUM|" + HashText(string.Join("\n", lines) + "\n"));
        return lines;
    }

    private static Manifest CloneManifest(Manifest source)
    {
        var result = new Manifest();
        foreach (KeyValuePair<string, string> item in source.Files) result.Files.Add(item.Key, item.Value);
        foreach (string directory in source.Directories) result.Directories.Add(directory);
        result.ShortcutName = source.ShortcutName;
        result.ShortcutHash = source.ShortcutHash;
        result.SourceHash = source.SourceHash;
        return result;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string entry in Directory.GetFileSystemEntries(current).OrderByDescending(value => value, PathComparer))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new SetupFailure("The setup source contains a reparse point. Setup stopped before copying files.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
                else
                    yield return entry;
            }
        }
    }

    private static void ValidateSource(string source)
    {
        if (!Directory.Exists(source) || IsReparsePoint(source))
            throw new SetupFailure("The setup source folder is missing or unsafe.");
        EnsureNoReparseOnAbsolutePathChain(source);
        if (!File.Exists(Path.Combine(source, "ppInk.exe")) ||
            !File.Exists(Path.Combine(source, "Setup.cmd")) ||
            !File.Exists(Path.Combine(source, "SetupHelper.exe")))
            throw new SetupFailure("The setup source is incomplete. Keep ppInk.exe, Setup.cmd and SetupHelper.exe together.");
    }

    private static bool ShouldExcludeFromPackage(string path)
    {
        string name = Path.GetFileName(path);
        string extension = Path.GetExtension(name);
        if (string.Equals(name, "install_microsoft_ink_dll.bat", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "crash.txt", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".strokes.txt", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".$$$", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".config$$$", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".pdb", StringComparison.OrdinalIgnoreCase))
            return true;

        string[] parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(part => string.Equals(part, ".git", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(part, "obj", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(part, "bin", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(part, ".pytest_cache", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(part, "packages", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsProtectedSetting(string relative)
    {
        string name = Path.GetFileName(relative);
        return ProtectedSettings.Any(setting => string.Equals(name, setting, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPersonalFile(string relative)
    {
        string name = Path.GetFileName(relative);
        return string.Equals(name, "crash.txt", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".strokes.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureParentDirectories(string root, string relative, HashSet<string> ownedDirectories)
    {
        string parent = Path.GetDirectoryName(relative);
        if (string.IsNullOrEmpty(parent)) return;
        string current = root;
        string accumulated = "";
        foreach (string segment in parent.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            accumulated = accumulated.Length == 0 ? segment : Path.Combine(accumulated, segment);
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current))
            {
                Directory.CreateDirectory(current);
                ownedDirectories.Add(accumulated);
            }
            if (IsReparsePoint(current))
                throw new SetupFailure("A destination folder is a reparse point. Setup stopped before copying files.");
        }
    }

    private static void EnsureDirectoryChain(string path, string allowedRoot)
    {
        string fullRoot = NormalizeDirectory(allowedRoot);
        string fullPath = NormalizeDirectory(path);
        if (!IsPathWithin(fullPath, fullRoot))
            throw new SetupFailure("The Start Menu shortcut path is outside the current user's AppData folder.");

        string relative = fullPath.Substring(fullRoot.Length).Trim(Path.DirectorySeparatorChar);
        string current = fullRoot;
        foreach (string segment in relative.Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) Directory.CreateDirectory(current);
            if (IsReparsePoint(current))
                throw new SetupFailure("A Start Menu folder is a reparse point. Setup stopped without writing there.");
        }
    }

    private static void EnsureNoReparseOnPath(string root, string relative, bool allowRoot)
    {
        ValidateRelativePath(relative, allowRoot);
        string current = NormalizeDirectory(root);
        if (Directory.Exists(current) && IsReparsePoint(current))
            throw new SetupFailure("The ppInk installation folder is a reparse point.");
        if (relative == ".") return;
        string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (i < segments.Length - 1 && File.Exists(current))
                throw new SetupFailure("A file blocks a managed folder path. No files were changed.");
            if ((Directory.Exists(current) || File.Exists(current)) && IsReparsePoint(current))
                throw new SetupFailure("A managed path contains a reparse point. Setup stopped to protect other data.");
        }
    }

    private static void EnsureNoReparseOnAbsolutePath(string path)
    {
        if (Directory.Exists(path) && IsReparsePoint(path))
            throw new SetupFailure("A destination folder is a reparse point. Setup stopped before writing files.");
    }

    private static void EnsureNoReparseOnAbsolutePathChain(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string root = Path.GetPathRoot(fullPath);
        string current = root;
        string remainder = fullPath.Substring(root.Length);
        foreach (string segment in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((Directory.Exists(current) || File.Exists(current)) && IsReparsePoint(current))
                throw new SetupFailure("A path component is a reparse point. Setup stopped to protect other data.");
        }
    }

    private static void ValidateRelativePath(string relative, bool allowRoot)
    {
        if (allowRoot && relative == ".") return;
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.IndexOf(':') >= 0 ||
            relative.IndexOf('|') >= 0 || relative.IndexOf('\0') >= 0)
            throw new SetupFailure("The installation manifest contains an invalid relative path. No files were removed.");

        string normalized = relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        foreach (string segment in normalized.Split(Path.DirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == "." || segment == ".." ||
                segment.EndsWith(" ", StringComparison.Ordinal) || segment.EndsWith(".", StringComparison.Ordinal) ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new SetupFailure("The installation manifest contains an unsafe relative path. No files were removed.");
        }

        string full = Path.GetFullPath(Path.Combine(Path.GetTempPath(), normalized));
        string tempRoot = NormalizeDirectory(Path.GetTempPath());
        if (!IsPathWithin(full, tempRoot))
            throw new SetupFailure("The installation manifest contains a path outside its allowed root.");
    }

    private static bool IsAllowedShortcutName(string name)
    {
        return string.Equals(name, "ppInk.lnk", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "ppInk (Current User).lnk", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHash(string value)
    {
        return value != null && value.Length == 64 && value.All(c =>
            (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'));
    }

    private static string HashFile(string path)
    {
        using (FileStream stream = File.OpenRead(path))
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static string HashText(string value)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
    }

    private static string NormalizeDirectory(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static string GetRelativePath(string root, string path)
    {
        string normalizedRoot = NormalizeDirectory(root);
        string fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("A setup source file resolved outside its source folder.");
        return fullPath.Substring(normalizedRoot.Length).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(NormalizeDirectory(left), NormalizeDirectory(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathWithin(string path, string root)
    {
        string normalizedPath = NormalizeDirectory(path);
        string normalizedRoot = NormalizeDirectory(root);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static string CreateTemporaryWorkspace()
    {
        string temp = Path.GetTempPath();
        if (!Directory.Exists(temp) || IsReparsePoint(temp))
            throw new SetupFailure("The current user's temporary folder is unavailable or unsafe.");
        EnsureNoReparseOnAbsolutePathChain(temp);
        string path = Path.Combine(temp, "ppInk-Setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteTemporaryWorkspace(string path)
    {
        try
        {
            if (!Directory.Exists(path) || IsReparsePoint(path)) return;
            foreach (string entry in Directory.GetFileSystemEntries(path))
            {
                if (IsReparsePoint(entry)) continue;
                if (File.Exists(entry)) File.Delete(entry);
            }
            Directory.Delete(path, false);
        }
        catch { }
    }

    private static void RemoveOwnedEmptyDirectories(string root, IEnumerable<string> owned)
    {
        foreach (string relative in owned.Where(path => path != ".").OrderByDescending(path => path.Length))
        {
            string path = Path.Combine(root, relative);
            try
            {
                EnsureNoReparseOnPath(root, relative, false);
                if (Directory.Exists(path) && !IsReparsePoint(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    Directory.Delete(path, false);
            }
            catch { }
        }

        if (owned.Contains(".", PathComparer))
            TryDeleteEmptyDirectory(root);
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !IsReparsePoint(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, false);
        }
        catch { }
    }
}
