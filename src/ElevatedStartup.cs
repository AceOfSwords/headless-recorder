using System.Diagnostics;
using System.Security;
using System.Text;

namespace Recorder;

/// <summary>
/// "Start with Windows" for a copy running as administrator, so it stays elevated after the
/// next login - for games that run as administrator, which no normal program's hotkey reaches.
///
/// The Run key cannot do this: Windows never starts anything elevated from it. A Task
/// Scheduler task with the highest run level can, without a prompt, and creating one takes
/// administrator rights once - which a copy that just came through Restart as administrator
/// has. Its settings are spelled out in XML because the defaults are wrong for a tray app:
/// a task is stopped after three days, killed when a laptop goes onto battery, and runs below
/// normal priority.
///
/// The cost is a security one. An elevated program that starts by itself is only as safe as
/// the folder it is started from: under C:\Program Files only an administrator can swap the
/// exe, but anything the user runs can replace it in a folder like C:\Recorder and then run as
/// administrator at the next login without a prompt. That is said in the log when it applies.
/// </summary>
internal static class ElevatedStartup
{
    private const string TaskName = AppInfo.Name;
    private static bool? _exists;

    public static bool Exists => _exists ??= RunSchtasks(["/query", "/tn", TaskName], out _);

    /// <summary>True if the exe sits where only an administrator can replace it.</summary>
    public static bool InProtectedFolder(string exe)
    {
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                 })
        {
            if (root.Length > 0 &&
                Path.GetFullPath(exe).StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                                                 StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool TryCreate(out string? error)
    {
        error = null;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) { error = "the executable path is unknown"; return false; }

        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{AppInfo.Name}, started as administrator at logon</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe) ?? "")}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        var file = Path.Combine(Path.GetTempPath(), $"{AppInfo.Name}-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            bool ok = RunSchtasks(["/create", "/tn", TaskName, "/xml", file, "/f"], out var output);
            _exists = null;
            if (!ok) { error = output; return false; }

            Log.Write($"start with Windows: scheduled task '{TaskName}' runs {exe} as administrator at logon");
            if (!InProtectedFolder(exe))
                Log.Write($"start with Windows: {Path.GetDirectoryName(exe)} is writable without administrator " +
                          "rights, so anything you run could replace the exe and be started as administrator " +
                          "at the next login. Install under C:\\Program Files to close that.");
            return true;
        }
        catch (Exception ex) { error = ex.Message.Split('\n')[0]; return false; }
        finally { try { File.Delete(file); } catch { } }
    }

    public static bool TryDelete(out string? error)
    {
        error = null;
        bool ok = RunSchtasks(["/delete", "/tn", TaskName, "/f"], out var output);
        _exists = null;
        if (ok) { Log.Write($"start with Windows: scheduled task '{TaskName}' removed"); return true; }
        error = output.Contains("denied", StringComparison.OrdinalIgnoreCase)
            ? "it starts as administrator, so turning it off needs administrator rights too: use Restart as administrator first"
            : output;
        return false;
    }

    private static bool RunSchtasks(string[] args, out string output)
    {
        output = string.Empty;
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } output = "schtasks timed out"; return false; }
            output = (stderr.Length > 0 ? stderr : stdout.Result).Trim().Split('\n')[0].Trim();
            return p.ExitCode == 0;
        }
        catch (Exception ex) { output = ex.Message.Split('\n')[0]; return false; }
    }
}
