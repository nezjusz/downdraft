using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;


public enum State { Queued, Downloading, Paused, Failed, Done, Scanning }

/// An error whose message is written for the user. Temporary ones are retried.
public class DownloadException : IOException
{
    public readonly bool Temporary;
    public DownloadException(string message, bool temporary = false) : base(message) { Temporary = temporary; }
}

// shortcut: one connection per file, split into ranges if servers that throttle per connection matter
[DataContract]
public class Download : INotifyPropertyChanged
{
    static readonly SemaphoreSlim Gate = new SemaphoreSlim(3);
    static int limit = 3;
    static readonly object NameLock = new object();
    public static Action<Download> Changed = delegate { };
    public static int RetryDelay = 2000;
    public static bool AutoScan;
    public static Engine[] Engines = new Engine[0];
    public static Func<string, string, Verdict> Ask = Scanner.Ask;
    public static string AppFolder = AppDomain.CurrentDomain.BaseDirectory;

    [DataMember] public string Url { get; private set; }
    [DataMember] public string Folder { get; private set; }
    [DataMember] public string Name { get; private set; }
    [DataMember] public string Validator { get; private set; }
    [DataMember] public long Received { get; private set; }
    [DataMember] public long Total { get; private set; }
    [DataMember] public State State { get; private set; }
    [DataMember] public string Error { get; private set; }
    [DataMember] public bool Archived { get; private set; }
    [DataMember] public string ScanResult { get; private set; }
    [DataMember] public bool Infected { get; private set; }
    [DataMember] public string Checksum { get; private set; }
    string busy, waiting;

    CancellationTokenSource cts;
    HttpWebRequest request;
    double speed;
    public Task Running { get; private set; }

    public string FilePath { get { return Path.Combine(Folder, Name); } }
    public string PartPath { get { return FilePath + ".part"; } }

    public Download(string url, string folder)
    {
        Uri uri;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri) || !IsWeb(uri))
            throw new ArgumentException("Enter a link that starts with http:// or https://");
        Url = uri.AbsoluteUri;
        Folder = folder;
        Name = SafeName(Uri.UnescapeDataString(uri.Segments[uri.Segments.Length - 1]));
        Total = -1;
        State = State.Paused;
    }

    [OnDeserialized]
    void Restore(StreamingContext c)
    {
        // The saved list is a plain file anyone could edit, so it gets the same checks as a server.
        Uri uri;
        if (Name == null || Folder == null || !Path.IsPathRooted(Folder) || !Uri.TryCreate(Url, UriKind.Absolute, out uri) || !IsWeb(uri))
            throw new SerializationException("Damaged download list");
        Name = SafeName(Name);
        if (Active) State = State.Paused;
    }

    static bool IsWeb(Uri uri) { return uri.Scheme == "http" || uri.Scheme == "https"; }

    /// Lowering the limit lets running downloads finish; it only holds back new ones.
    public static void SetLimit(int value)
    {
        if (value > limit) Gate.Release(value - limit);
        for (int i = value; i < limit; i++) Gate.WaitAsync();
        limit = value;
    }

    public bool Active { get { return State == State.Queued || State == State.Downloading || State == State.Scanning; } }

    public void Start()
    {
        if (Active || State == State.Done) return;
        cts = new CancellationTokenSource();
        Error = null;
        Set(State.Queued);
        Running = Run(cts.Token);
    }

    public void Pause() { if (cts != null) cts.Cancel(); }

    /// Stops the download and deletes the partial file. A finished file is never touched.
    public async Task Discard()
    {
        Pause();
        if (Running != null) await Running;
        // No validator means we never created a part file, so one with this name is not ours.
        if (State != State.Done && Received > 0) File.Delete(PartPath);
    }

    async Task Run(CancellationToken ct)
    {
        try
        {
            await Gate.WaitAsync(ct);
            try { await TransferWithRetries(ct); }
            finally { Gate.Release(); }
            Set(State.Done);
        }
        catch (Exception e)
        {
            waiting = null;
            if (!ct.IsCancellationRequested) Error = Explain(e).Message;
            Set(ct.IsCancellationRequested ? State.Paused : State.Failed);
        }
    }

    async Task TransferWithRetries(CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            long before = Received;
            DownloadException problem;
            try
            {
                await Task.Run(() => Transfer(ct));
                return;
            }
            catch (Exception e)
            {
                problem = Explain(e);
                if (ct.IsCancellationRequested || !problem.Temporary) throw;
            }
            if (Received > before) attempt = 0; // it is getting somewhere
            if (attempt == 5) throw problem;
            int delay = Math.Min(RetryDelay << attempt, 30000);
            waiting = problem.Message + " Trying again in " + Math.Ceiling(delay / 1000.0) + " s";
            Notify();
            await Task.Delay(delay, ct);
        }
    }

    public static DownloadException Explain(Exception e)
    {
        var known = e as DownloadException;
        if (known != null) return known;
        var web = e as WebException ?? e.InnerException as WebException;
        if (web != null)
        {
            var response = web.Response as HttpWebResponse;
            if (response != null)
            {
                int code = (int)response.StatusCode;
                if (code == 404 || code == 410) return new DownloadException("File not found on the server.");
                if (code == 401 || code == 403) return new DownloadException("The server refused access. The link may have expired or need a sign-in.");
                if (code == 429) return new DownloadException("The server is getting too many requests.", true);
                if (code == 408 || code >= 500) return new DownloadException("The server has a problem (" + code + ").", true);
                return new DownloadException("The server refused the request (" + code + ").");
            }
            if (web.Status == WebExceptionStatus.TrustFailure) return new DownloadException("Blocked: the site's security certificate is not valid.");
            if (web.Status == WebExceptionStatus.SecureChannelFailure) return new DownloadException("Could not make a secure connection to the site.");
            if (web.Status == WebExceptionStatus.NameResolutionFailure) return new DownloadException("Could not find the server.", true);
            if (web.Status == WebExceptionStatus.ConnectFailure) return new DownloadException("Could not connect to the server.", true);
            if (web.Status == WebExceptionStatus.Timeout) return new DownloadException("The server took too long to answer.", true);
            return new DownloadException("The connection was lost.", true);
        }
        if (e.InnerException is System.Net.Sockets.SocketException) return new DownloadException("The connection was lost.", true);
        switch (e.HResult & 0xFFFF)
        {
            case 112: return new DownloadException("The disk is full.");
            case 225: case 226: return new DownloadException("Your antivirus blocked this file because it contains a threat.");
        }
        if (e is UnauthorizedAccessException) return new DownloadException("No permission to save in the download folder.");
        if (e is DirectoryNotFoundException) return new DownloadException("The download folder no longer exists.");
        return new DownloadException("Could not save the file. " + e.Message);
    }

    void Transfer(CancellationToken ct)
    {
        waiting = Checksum = null;
        speed = 0;
        Set(State.Downloading);
        long offset = Received > 0 && Validator != null && File.Exists(PartPath) ? new FileInfo(PartPath).Length : 0;
        if (offset == 0 || offset != Total)
        {
            using (ct.Register(() => { var r = request; if (r != null) r.Abort(); }))
            using (var response = Open(offset, ct))
                Save(response, offset, ct);
        }
        if (Total >= 0 && Received != Total) throw new DownloadException("The connection was lost.", true);
        Total = Received;
        MarkFromWeb(PartPath);
        ScanResult = null;
        if (AutoScan)
        {
            // The file only gets its real name once every chosen engine says it is clean.
            Set(State.Scanning);
            var verdict = ScanFile(PartPath);
            if (verdict == Verdict.Threat)
            {
                File.Delete(PartPath);
                Forget();
                throw new DownloadException(ScanResult + ". The file was deleted.");
            }
            if (!File.Exists(PartPath))
            {
                Forget();
                throw new DownloadException("Your antivirus removed this file.");
            }
            if (verdict == Verdict.Failed) throw new DownloadException(ScanResult + ". Retry to scan again.");
            ct.ThrowIfCancellationRequested();
        }
        lock (NameLock)
        {
            var part = PartPath;
            if (File.Exists(FilePath)) Name = FreeName(Name);
            File.Move(part, FilePath);
        }
    }

    void Forget() { Received = 0; Total = -1; Validator = null; }

    Verdict ScanFile(string path)
    {
        var engines = Engines;
        foreach (var engine in engines)
        {
            var verdict = Ask(engine.Id, path);
            if (verdict == Verdict.Clean) continue;
            ScanResult = (verdict == Verdict.Threat ? "Threat found by " : "Could not be scanned by ") + engine.Name;
            return verdict;
        }
        ScanResult = engines.Length == 0 ? "No anti-malware engine is selected" : "No threats found by " + string.Join(" and ", engines.Select(e => e.Name));
        return engines.Length == 0 ? Verdict.Failed : Verdict.Clean;
    }

    /// Scans a finished file again. Deleting it is left to the caller, because the user may have relied on it since.
    public async Task<Verdict> Rescan()
    {
        busy = "Scanning for malware";
        Set(State);
        var verdict = await Task.Run(() => ScanFile(FilePath));
        busy = null;
        Infected = verdict == Verdict.Threat;
        Set(State);
        return verdict;
    }

    /// The SHA-256 in the text, or null. Sites often publish it next to the file name.
    public static string FindHash(string text)
    {
        var m = Regex.Match(text, @"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])");
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    public async Task Verify(string hash)
    {
        busy = "Checking the checksum";
        Set(State);
        try
        {
            var actual = await Task.Run(() =>
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var file = File.OpenRead(FilePath))
                    return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            });
            Checksum = actual == hash ? "Checksum matches" : Mismatch;
        }
        finally
        {
            busy = null;
            Set(State);
        }
    }
    const string Mismatch = "Checksum does NOT match";

    public void DeleteInfected()
    {
        File.Delete(FilePath);
        Forget();
        Infected = Archived = false;
        Error = ScanResult + ". The file was deleted.";
        Set(State.Failed);
    }

    HttpWebResponse Open(long offset, CancellationToken ct)
    {
        var uri = new Uri(Url);
        for (int hop = 0; hop < 10; hop++)
        {
            request = (HttpWebRequest)WebRequest.Create(uri);
            ct.ThrowIfCancellationRequested();
            request.AllowAutoRedirect = false; // each hop is checked below
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Downdraft/1.0";
            request.Timeout = request.ReadWriteTimeout = 30000;
            if (offset > 0)
            {
                request.AddRange(offset);
                request.Headers["If-Range"] = Validator; // the server resends everything if the file changed
            }
            var response = (HttpWebResponse)request.GetResponse();
            int code = (int)response.StatusCode;
            if (code == 200 || code == 206) return response;
            var location = response.Headers["Location"];
            response.Close();
            if (code < 301 || code > 308 || location == null) throw new DownloadException("The server sent an unexpected reply (" + code + ").");
            uri = Redirect(uri, location);
        }
        throw new DownloadException("The link redirects too many times.");
    }

    public static Uri Redirect(Uri from, string location)
    {
        Uri to;
        if (!Uri.TryCreate(from, location, out to) || !IsWeb(to)) throw new DownloadException("Blocked: the link redirects to something that is not a web address.");
        if (from.Scheme == "https" && to.Scheme != "https") throw new DownloadException("Blocked: the link redirects from a secure site to an insecure one.");
        return to;
    }

    void Save(HttpWebResponse response, long offset, CancellationToken ct)
    {
        bool resumed = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (resumed && !(response.Headers["Content-Range"] ?? "").StartsWith("bytes " + offset + "-"))
            throw new DownloadException("The server sent the wrong part of the file.");

        FileStream file;
        lock (NameLock)
        {
            if (!resumed && Received == 0)
                Name = FreeName(Unplantable(NameFrom(response)));
            file = new FileStream(PartPath, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read);
        }
        using (file)
        using (var body = response.GetResponseStream())
        {
            if (!resumed) offset = 0;
            Received = offset;
            Total = response.ContentLength < 0 ? -1 : offset + response.ContentLength;
            var etag = response.Headers["ETag"];
            Validator = etag != null && !etag.StartsWith("W/") ? etag : response.Headers["Last-Modified"];
            Set(State.Downloading);

            var buffer = new byte[81920];
            var clock = Stopwatch.StartNew();
            long last = Received;
            speed = 0;
            int n;
            while ((n = body.Read(buffer, 0, buffer.Length)) > 0)
            {
                file.Write(buffer, 0, n);
                Received += n;
                ct.ThrowIfCancellationRequested();
                if (clock.ElapsedMilliseconds < 250) continue;
                double now = (Received - last) / clock.Elapsed.TotalSeconds;
                speed = speed == 0 ? now : speed * 0.8 + now * 0.2;
                last = Received;
                clock.Restart();
                Notify();
            }
        }
    }

    string FreeName(string name)
    {
        var result = name;
        for (int i = 1; File.Exists(Path.Combine(Folder, result)) || File.Exists(Path.Combine(Folder, result + ".part")); i++)
            result = Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name);
        return result;
    }

    static string NameFrom(HttpWebResponse response)
    {
        var header = response.Headers["Content-Disposition"] ?? "";
        var m = Regex.Match(header, @"filename\*\s*=\s*UTF-8'[^']*'([^;]+)", RegexOptions.IgnoreCase);
        if (m.Success) return SafeName(Uri.UnescapeDataString(m.Groups[1].Value.Trim()));
        m = Regex.Match(header, "filename\\s*=\\s*(?:\"([^\"]+)\"|([^;]+))", RegexOptions.IgnoreCase);
        // .NET reads headers as Latin-1, but servers send UTF-8.
        if (m.Success) return SafeName(Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes((m.Groups[1].Value + m.Groups[2].Value).Trim())));
        var parts = response.ResponseUri.Segments;
        return SafeName(Uri.UnescapeDataString(parts[parts.Length - 1]));
    }

    /// Windows would load these from next to our own .exe, so a download must not be able to put them there.
    string Unplantable(string name)
    {
        bool ours = string.Equals(Path.GetFullPath(Folder).TrimEnd('\\'), Path.GetFullPath(AppFolder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return ours && Regex.IsMatch(name, @"\.(dll|config|manifest)$", RegexOptions.IgnoreCase) ? name + ".download" : name;
    }

    /// Server-supplied names must never escape the folder or hit a reserved device name.
    public static string SafeName(string name)
    {
        name = name.Substring(name.LastIndexOfAny(new[] { '/', '\\' }) + 1);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = Regex.Replace(name, @"[\p{Cf}\p{Cc}\p{Zl}\p{Zp}]", ""); // invisible characters can make "exe" look like "jpg"
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length > 150)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            name = name.Substring(0, 150 - ext.Length) + ext;
        }
        if (name == "") return "download";
        // Explorer acts on these just by showing the folder, or they start other programs.
        if (Regex.IsMatch(name, @"(^desktop\.ini|\.(lnk|url|scf|local|library-ms|search-ms|searchconnector-ms))$", RegexOptions.IgnoreCase)) name += ".download";
        return Regex.IsMatch(name, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase) ? "_" + name : name;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    /// Same marker browsers add, so SmartScreen and Office still check the file.
    static void MarkFromWeb(string path)
    {
        using (var handle = CreateFile(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                if (Marshal.GetLastWin32Error() == 123) return; // FAT and exFAT drives have no streams
                throw new DownloadException("Could not mark the file as coming from the internet.");
            }
            var text = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            using (var stream = new FileStream(handle, FileAccess.Write)) stream.Write(text, 0, text.Length);
        }
    }

    public void ToggleArchived() { Archived = !Archived; Set(State); }

    // What the list shows
    public string Tab { get { return Archived ? "Archived" : IsDone ? "Done" : IsFailed ? "Errored" : State == State.Paused ? "Paused" : "Downloading"; } }
    public void NotifyTab() { if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Tab")); }
    public bool IsDone { get { return State == State.Done; } }
    public bool IsFailed { get { return State == State.Failed; } }
    public bool CanScan { get { return IsDone && busy == null; } }
    public bool IsBad { get { return IsFailed || Infected || Checksum == Mismatch; } }
    public bool NotDone { get { return !IsDone; } }
    public bool Unknown { get { return State == State.Downloading && Total < 0; } }
    public double Percent { get { return Total > 0 ? 100.0 * Received / Total : 0; } }
    public string ActionLabel { get { return Active ? "Pause" : IsFailed ? "Retry" : "Resume"; } }
    public string ActionGlyph { get { return Active ? "\uE769" : IsFailed ? "\uE72C" : "\uE768"; } }
    public string Detail
    {
        get
        {
            var size = Total < 0 ? Size(Received) : Size(Received) + " of " + Size(Total);
            if (IsDone) return Size(Received) + "  ·  " + (busy ?? (ScanResult ?? "Not scanned") + (Checksum == null ? "" : "  ·  " + Checksum)) + (Url.StartsWith("http:") ? "  ·  Link was not encrypted" : "");
            if (IsFailed) return Error;
            if (State == State.Paused) return "Paused  ·  " + size;
            if (State == State.Queued) return "Waiting";
            if (waiting != null) return waiting;
            if (State == State.Scanning) return "Scanning for malware";
            if (speed <= 0) return Received > 0 ? size : "Connecting";
            var text = size + "  ·  " + Size((long)speed) + "/s";
            return Total < 0 ? text : text + "  ·  " + Left((Total - Received) / speed);
        }
    }

    static string Left(double s)
    {
        return s < 60 ? Math.Ceiling(s) + " s left" : s < 3600 ? Math.Ceiling(s / 60) + " min left" : (s / 3600).ToString("0.0") + " h left";
    }

    public static string Size(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double v = bytes;
        int i = -1;
        while (v >= 1024 && i < 3) { v /= 1024; i++; }
        return v.ToString(v < 10 ? "0.0" : "0") + " " + new[] { "KB", "MB", "GB", "TB" }[i];
    }

    void Set(State state) { State = state; Notify(); Changed(this); }
    void Notify() { if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("")); }
    public event PropertyChangedEventHandler PropertyChanged;
}
