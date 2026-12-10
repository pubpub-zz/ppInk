using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
internal static class CompatibilityRunner
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: CompatibilityRunner.exe <ppInk.exe> <culture-name> <report-path> [--save-config] [image-path ...]");
            return 1;
        }

        string appPath = Path.GetFullPath(args[0]);
        string cultureName = args[1];
        string reportPath = Path.GetFullPath(args[2]);
        CultureInfo expectedCulture = CultureInfo.GetCultureInfo(cultureName);
        Assembly app = Assembly.LoadFrom(appPath);
        Exception failure = null;
        string actualCultureName = null;
        var failures = new List<string>();
        ManualResetEvent finished = new ManualResetEvent(false);
        Thread appThread = new Thread(() =>
        {
            Thread.CurrentThread.CurrentCulture = expectedCulture;
            Thread.CurrentThread.CurrentUICulture = expectedCulture;
            actualCultureName = CultureInfo.CurrentCulture.Name;
            try { app.EntryPoint.Invoke(null, new object[] { new string[0] }); }
            catch (TargetInvocationException ex) { failure = ex.InnerException ?? ex; }
            catch (Exception ex) { failure = ex; }
            finally { finished.Set(); }
        });
        appThread.IsBackground = true;
        appThread.SetApartmentState(ApartmentState.STA);
        appThread.Start();
        Type program = app.GetType("gInk.Program", true);
        FieldInfo formField = program.GetField("frm", BindingFlags.Static | BindingFlags.Public);
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !finished.WaitOne(100))
        {
            if (formField.GetValue(null) != null) break;
        }
        if (failure != null)
        {
            File.WriteAllText(reportPath, "Culture=" + cultureName + Environment.NewLine + failure.ToString());
            return 2;
        }
        object callForm = formField.GetValue(null);
        if (callForm == null)
        {
            File.WriteAllText(reportPath, "Culture=" + cultureName + Environment.NewLine + "Program.frm was not initialized.");
            return 3;
        }
        object root = callForm.GetType().GetField("Root", BindingFlags.Instance | BindingFlags.Public).GetValue(callForm);
        Type rootType = root.GetType();
        object local = rootType.GetField("Local", BindingFlags.Instance | BindingFlags.Public).GetValue(root);
        string language = (string)local.GetType().GetField("CurrentLanguageFile").GetValue(local);
        string fillings = (string)local.GetType().GetField("ListFillingsText").GetValue(local);
        string cursorArrowText = (string)local.GetType().GetField("OptionsGeneralCanvascursorArrow").GetValue(local);
        object heads = rootType.GetField("ArrowHead").GetValue(root);
        object tails = rootType.GetField("ArrowTail").GetValue(root);
        object stamps = rootType.GetField("StampFileNames").GetValue(root);
        IList headList = (IList)heads;
        IList tailList = (IList)tails;
        int stampSize = (int)rootType.GetField("StampSize").GetValue(root);
        int imageStampFilling = (int)rootType.GetField("ImageStampFilling").GetValue(root);
        int toolbarOrientation = (int)rootType.GetField("ToolbarOrientation").GetValue(root);
        FieldInfo currentArrowField = rootType.GetField("CurrentArrow");
        int currentArrow = (int)currentArrowField.GetValue(root);
        int initialHeadCount = headList.Count;
        int initialTailCount = tailList.Count;
        if (!string.Equals(actualCultureName, expectedCulture.Name, StringComparison.OrdinalIgnoreCase))
            failures.Add("The application changed the requested culture.");
        if (string.IsNullOrWhiteSpace(language)) failures.Add("No language resource was selected.");
        if (string.IsNullOrWhiteSpace(fillings)) failures.Add("The localized filling list is empty.");
        if (initialHeadCount == 0 || initialHeadCount != initialTailCount || currentArrow < 0 || currentArrow >= initialHeadCount)
            failures.Add("Arrow definitions or CurrentArrow are out of range after startup.");
        var previousHeads = new List<string>();
        var previousTails = new List<string>();
        foreach (object value in headList) previousHeads.Add((string)value);
        foreach (object value in tailList) previousTails.Add((string)value);
        MethodInfo ensureArrows = rootType.GetMethod("EnsureArrowDefinitions", BindingFlags.Instance | BindingFlags.NonPublic);
        ensureArrows.Invoke(root, null);
        bool validDefinitionsPreserved = headList.Count == previousHeads.Count && tailList.Count == previousTails.Count && (int)currentArrowField.GetValue(root) == currentArrow;
        for (int i = 0; validDefinitionsPreserved && i < headList.Count; i++)
            validDefinitionsPreserved = string.Equals((string)headList[i], previousHeads[i], StringComparison.Ordinal) && string.Equals((string)tailList[i], previousTails[i], StringComparison.Ordinal);
        if (!validDefinitionsPreserved) failures.Add("EnsureArrowDefinitions changed valid existing definitions.");
        headList.Clear(); tailList.Clear(); ensureArrows.Invoke(root, null);
        string emptyArrowRecovery = headList.Count + "/" + tailList.Count;
        headList.Clear(); tailList.Clear(); headList.Add("HeadA"); headList.Add("HeadB"); ensureArrows.Invoke(root, null);
        string headOnlyRecovery = headList.Count + "/" + tailList.Count;
        headList.Clear(); tailList.Clear(); tailList.Add("TailA"); tailList.Add("TailB"); tailList.Add("TailC"); ensureArrows.Invoke(root, null);
        string tailOnlyRecovery = headList.Count + "/" + tailList.Count;
        currentArrowField.SetValue(root, 99); ensureArrows.Invoke(root, null);
        int invalidArrowRecovery = (int)currentArrowField.GetValue(root);
        if (emptyArrowRecovery != "1/1") failures.Add("Empty arrow definitions were not repaired as expected.");
        if (headOnlyRecovery != "2/2") failures.Add("Head-only definitions were not paired as expected.");
        if (tailOnlyRecovery != "3/3") failures.Add("Tail-only definitions were not paired as expected.");
        if (invalidArrowRecovery != 0) failures.Add("An invalid CurrentArrow was not reset to a valid index.");
        string output = "Status=" + (failures.Count == 0 ? "PASS" : "FAIL") + Environment.NewLine +
            "Culture=" + actualCultureName + Environment.NewLine + "Language=" + language + Environment.NewLine + "CanvasCursorArrow=" + cursorArrowText + Environment.NewLine +
            "StampSize=" + stampSize + Environment.NewLine + "ImageStampFilling=" + imageStampFilling + Environment.NewLine + "ToolbarOrientation=" + toolbarOrientation + Environment.NewLine +
            "Fillings=" + fillings + Environment.NewLine + "ClipArts=" + stamps.GetType().GetProperty("Count").GetValue(stamps, null) + Environment.NewLine +
            "ArrowHeads=" + initialHeadCount + Environment.NewLine + "ArrowTails=" + initialTailCount + Environment.NewLine + "CurrentArrow=" + currentArrow + Environment.NewLine +
            "ValidArrowDefinitionsPreserved=" + validDefinitionsPreserved + Environment.NewLine + "EmptyArrowRecovery=" + emptyArrowRecovery + Environment.NewLine +
            "HeadOnlyRecovery=" + headOnlyRecovery + Environment.NewLine + "TailOnlyRecovery=" + tailOnlyRecovery + Environment.NewLine +
            "InvalidCurrentArrowRecovery=" + invalidArrowRecovery;
        for (int i = 3; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--save-config", StringComparison.Ordinal))
            {
                rootType.GetMethod("SaveOptions").Invoke(root, new object[] { "config.ini" });
                output += Environment.NewLine + "SaveOptions=completed";
                continue;
            }
            object formCollection = rootType.GetField("FormCollection").GetValue(root);
            object clipArtDialog = formCollection.GetType().GetField("ClipartsDlg").GetValue(formCollection);
            try
            {
                clipArtDialog.GetType().GetMethod("LoadImage").Invoke(clipArtDialog, new object[] { args[i] });
                output += Environment.NewLine + "ClipArtProbe=" + args[i] + ": loaded";
            }
            catch (TargetInvocationException ex)
            {
                Exception actual = ex.InnerException ?? ex;
                output += Environment.NewLine + "ClipArtProbe=" + args[i] + ": " + actual.GetType().FullName + Environment.NewLine + actual.Message;
            }
        }
        if (failures.Count > 0)
            output += Environment.NewLine + "Failures=" + string.Join("; ", failures.ToArray());
        File.WriteAllText(reportPath, output);
        return failures.Count == 0 ? 0 : 4;
    }
}
