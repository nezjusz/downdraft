using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

public enum Verdict { Clean, Threat, Failed }

/// An antivirus whose command-line scanner is documented and reports a clear result.
public class Engine
{
    public string Id, Name, Keyword, Publisher, RegistryKey, RegistryValue, File, Arguments;
    public Func<int, string, Verdict> Read;

    /// The location comes from HKEY_LOCAL_MACHINE, which only administrators can change.
    public string Exe
    {
        get
        {
            using (var hklm = RegistryKey_())
            using (var key = hklm.OpenSubKey(RegistryKey))
            {
                var folder = key == null ? null : key.GetValue(RegistryValue) as string;
                if (string.IsNullOrEmpty(folder) || !Path.IsPathRooted(folder)) return null;
                var exe = Path.Combine(folder, File);
                return System.IO.File.Exists(exe) ? exe : null;
            }
        }
    }

    static Microsoft.Win32.RegistryKey RegistryKey_() { return Microsoft.Win32.RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64); }
}

public static class Scanner
{
    public const string HelperArgument = "--scan-helper";

    public static readonly Engine[] Supported =
    {
        new Engine
        {
            Id = "defender", Name = "Microsoft Defender", Keyword = "Defender", Publisher = "Microsoft Corporation",
            RegistryKey = @"SOFTWARE\Microsoft\Windows Defender", RegistryValue = "InstallLocation", File = "MpCmdRun.exe",
            Arguments = "-Scan -ScanType 3 -DisableRemediation -File \"{0}\"",
            Read = ReadDefender
        },
        new Engine
        {
            Id = "eset", Name = "ESET", Keyword = "ESET", Publisher = "ESET",
            RegistryKey = @"SOFTWARE\ESET\ESET Security\CurrentVersion\Info", RegistryValue = "InstallDir", File = "ecls.exe",
            Arguments = "/files /no-quarantine /clean-mode=none \"{0}\"",
            Read = (code, text) => code == 0 ? Verdict.Clean : code == 1 || code == 50 ? Verdict.Threat : Verdict.Failed
        }
    };

    /// Defender uses exit code 2 for both threats and errors, and 0 for skipped files, so its text decides too.
    public static Verdict ReadDefender(int code, string text)
    {
        if (Regex.IsMatch(text, @"found [1-9]\d* threat", RegexOptions.IgnoreCase)) return Verdict.Threat;
        return code == 0 && text.Contains("found no threats") ? Verdict.Clean : Verdict.Failed;
    }

    public static Engine[] Available() { return Supported.Where(e => e.Exe != null).ToArray(); }

    /// Names of installed antivirus products that this app has no reliable way to start.
    public static string[] Unsupported()
    {
        // Malwarebytes often runs beside another antivirus without registering in Security Center.
        var malwarebytes = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Malwarebytes\Anti-Malware\MBAM.exe");
        var extra = File.Exists(malwarebytes) ? new[] { "Malwarebytes" } : new string[0];
        return Registered().Where(n => extra.Length == 0 || !n.StartsWith("Malwarebytes")).Concat(extra).ToArray();
    }

    static string[] Registered()
    {
        try
        {
            using (var search = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName FROM AntiVirusProduct"))
                return search.Get().Cast<ManagementObject>().Select(p => (string)p["displayName"])
                    .Where(n => !Supported.Any(e => e.Exe != null && n.IndexOf(e.Keyword, StringComparison.OrdinalIgnoreCase) >= 0)).Distinct().ToArray();
        }
        catch (ManagementException) { return new string[0]; } // Windows Server has no Security Center
        catch (COMException) { return new string[0]; }
    }

    // ---- App side. The app itself is barred from starting programs, so it asks the helper.

    static Process helper;

    /// Must run before Shell.BlockChildren.
    public static void StartHelper()
    {
        helper = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, HelperArgument)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        });
    }

    public static Verdict Ask(string id, string path)
    {
        if (helper == null) return Verdict.Failed;
        lock (helper)
        {
            try
            {
                helper.StandardInput.WriteLine(id + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
                helper.StandardInput.Flush();
                Verdict verdict;
                return Enum.TryParse(helper.StandardOutput.ReadLine(), out verdict) && Enum.IsDefined(typeof(Verdict), verdict) ? verdict : Verdict.Failed;
            }
            catch (IOException) { return Verdict.Failed; }
        }
    }

    // ---- Helper side. It can start the scanners listed above and nothing else, and exits with the app.

    public static void RunHelper()
    {
        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            var verdict = Verdict.Failed;
            try
            {
                var parts = line.Split(' ');
                verdict = Scan(Supported.Single(e => e.Id == parts[0]), Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])));
            }
            catch (Exception) { } // whatever went wrong, the file was not proven clean
            Console.Out.WriteLine(verdict);
            Console.Out.Flush();
        }
    }

    public static Verdict Scan(Engine engine, string path)
    {
        var exe = engine.Exe;
        if (exe == null || !Path.IsPathRooted(path) || path.Contains("\"") || !File.Exists(path) || !IsSignedBy(exe, engine.Publisher)) return Verdict.Failed;
        var output = new StringBuilder();
        using (var p = new Process())
        {
            p.StartInfo = new ProcessStartInfo(exe, string.Format(engine.Arguments, path)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(exe) };
            p.OutputDataReceived += (s, e) => { lock (output) output.AppendLine(e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            if (!p.WaitForExit(15 * 60 * 1000)) { p.Kill(); return Verdict.Failed; }
            p.WaitForExit(); // also waits for the last output
            // The file name is chosen by the server, so it must not be able to fake a result.
            return engine.Read(p.ExitCode, output.ToString().Replace(path, ""));
        }
    }

    public static bool IsSignedBy(string path, string publisher)
    {
        var file = new WinTrustFile { Size = (uint)Marshal.SizeOf(typeof(WinTrustFile)), Path = path };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WinTrustFile)));
        try
        {
            Marshal.StructureToPtr(file, filePointer, false);
            var data = new WinTrustData { Size = (uint)Marshal.SizeOf(typeof(WinTrustData)), UiChoice = 2, UnionChoice = 1, File = filePointer, ProviderFlags = 0x1000 };
            if (WinVerifyTrust(new IntPtr(-1), new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"), ref data) != 0) return false;
            using (var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path)))
                return certificate.GetNameInfo(X509NameType.SimpleName, false).StartsWith(publisher)
                    || Regex.IsMatch(certificate.Subject, "(^|, )O=\"?" + Regex.Escape(publisher));
        }
        finally
        {
            Marshal.DestroyStructure(filePointer, typeof(WinTrustFile));
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [DllImport("wintrust", CharSet = CharSet.Unicode)]
    static extern int WinVerifyTrust(IntPtr window, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WinTrustData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }
}
