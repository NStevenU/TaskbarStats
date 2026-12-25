using System.Diagnostics;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace TaskbarStats.Ui;

/// <summary>
/// Start with Windows through a Task Scheduler logon task that runs with the highest privileges, so the app
/// starts as administrator without a UAC prompt (needed for CPU / motherboard sensors). Only a copy installed in
/// Program Files gets that: anyone could swap the exe of a portable copy and so gain administrator rights, which is
/// why a portable copy starts with normal rights. Creating or deleting the task needs administrator rights once; the
/// old per-user Run key is cleaned up on every change.
/// </summary>
internal static class Autostart
{
    const string TaskName = "TaskbarStats";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo(SchTasks, $"/Query /TN \"{TaskName}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>The program lies in Program Files, where only administrators can replace it.</summary>
    public static bool IsInstalled { get; } = InProgramFiles(Environment.ProcessPath);

    static bool InProgramFiles(string? exe)
    {
        if (exe == null) return false;
        string full = Path.GetFullPath(exe);
        foreach (var f in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string root = Environment.GetFolderPath(f);
            if (root.Length > 0 && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Does the startup task run exactly this program with administrator rights?</summary>
    public static bool StartsThisElevated()
    {
        if (!IsInstalled || Environment.ProcessPath is not { } exe) return false;
        try
        {
            var psi = new ProcessStartInfo(SchTasks, $"/Query /TN \"{TaskName}\" /XML")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            string xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return p.ExitCode == 0 && xml.Contains("HighestAvailable")
                && xml.Contains("<Command>" + SecurityElement.Escape(exe) + "</Command>", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Full path, so that no file of the same name next to a portable copy is ever started instead.</summary>
    public static readonly string SchTasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>Returns false when the change was not made (UAC declined, policy).</summary>
    public static bool Set(bool on)
    {
        RemoveRunKey();
        string? xml = null;
        FileStream? hold = null;
        try
        {
            string args;
            if (on)
            {
                string? exe = Environment.ProcessPath;
                if (exe == null) return false;
                xml = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".xml");
                File.WriteAllText(xml, TaskXml(exe, IsInstalled), Encoding.Unicode);
                hold = new FileStream(xml, FileMode.Open, FileAccess.Read, FileShare.Read);     // nobody edits it before schtasks has read it
                args = $"/Create /TN \"{TaskName}\" /XML \"{xml}\" /F";
            }
            else args = $"/Delete /TN \"{TaskName}\" /F";

            var psi = new ProcessStartInfo(SchTasks, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p != null && p.ExitCode == 0;
        }
        catch { return false; }                       // UAC declined or blocked by policy
        finally
        {
            hold?.Dispose();
            if (xml != null) try { File.Delete(xml); } catch { }
        }
    }

    static void RemoveRunKey()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey, true); k?.DeleteValue(TaskName, false); }
        catch { }
    }

    static string TaskXml(string exe, bool elevated)
    {
        string level = elevated ? "HighestAvailable" : "LeastPrivilege";
        string arg = elevated ? "" : $"<Arguments>{Elevation.NoElevate}</Arguments>";
        string user = SecurityElement.Escape(WindowsUser());
        string path = SecurityElement.Escape(exe);
        string dir = SecurityElement.Escape(Path.GetDirectoryName(exe) ?? "");
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts the TaskbarStats widget at logon.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>{level}</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
              </Settings>
              <Actions Context="Author"><Exec><Command>{path}</Command>{arg}<WorkingDirectory>{dir}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
    }

    static string WindowsUser() => System.Security.Principal.WindowsIdentity.GetCurrent().Name;
}

/// <summary>Administrator check and the "start elevated" relaunch used when the program is opened normally.</summary>
internal static class Elevation
{
    /// <summary>Argument of the portable copy's startup task: no UAC prompt at every sign-in.</summary>
    public const string NoElevate = "--no-elevate";

    public static bool IsAdmin()
    {
        try { return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    /// <summary>
    /// Start an elevated copy and report whether it was launched (then this process should exit). Uses the startup
    /// task when it exists (no prompt at all), otherwise the normal UAC prompt; declining the prompt returns false.
    /// </summary>
    public static bool Relaunch(string[] args)
    {
        try
        {
            if (Autostart.StartsThisElevated())
            {
                var run = new System.Diagnostics.ProcessStartInfo(Autostart.SchTasks, "/Run /TN \"TaskbarStats\"")
                { UseShellExecute = false, CreateNoWindow = true };
                using var p = System.Diagnostics.Process.Start(run);
                p?.WaitForExit(5000);
                if (p != null && p.ExitCode == 0) return true;
            }
            string? exe = Environment.ProcessPath;
            if (exe == null) return false;
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe) ?? "" };
            foreach (var a in args) psi.ArgumentList.Add(a);
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch { return false; }                       // UAC declined: carry on without administrator rights
    }
}
