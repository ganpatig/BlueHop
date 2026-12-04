using System.Diagnostics;

namespace BlueHop;

/// <summary>Lets the other devices' messages in: one inbound rule, UDP 47810, local network only.</summary>
public static class Firewall
{
    const string RuleName = "BlueHop (local network)";

    public static bool RuleExists()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{RuleName}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    public static bool AddRule()
    {
        try
        {
            var exe = Environment.ProcessPath!;
            var p = Process.Start(new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=UDP localport={Net.Port} remoteip=localsubnet program=\"{exe}\" profile=any")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // user said No to the UAC prompt
    }
}
