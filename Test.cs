using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// Runs the engine against a small local server that can throttle, cut connections and change files.
static class Test
{
    static byte[] data = new byte[3000000];
    static volatile string etag = "\"v1\"";
    static volatile bool cut;
    static volatile int resumes;
    static int drops, open, mostOpen;

    static void Serve(TcpClient client)
    {
        try
        {
            using (client)
            using (var s = client.GetStream())
            {
                var reader = new StreamReader(s);
                string path = (reader.ReadLine() ?? "GET /404").Split(' ')[1], line, range = null, last = null, ifRange = null;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                {
                    if (line.StartsWith("Range:")) { range = Regex.Match(line, @"\d+").Value; last = Regex.Match(line, @"-(\d+)").Groups[1].Value; }
                    if (line.StartsWith("If-Range:")) ifRange = line.Substring(9).Trim();
                }
                bool ranged = range != null && ifRange == etag && path != "/norange" && path != "/split-liar";
                int from = ranged ? int.Parse(range) : 0;
                int to = ranged && !string.IsNullOrEmpty(last) ? int.Parse(last) + 1 : data.Length;
                int now = path.StartsWith("/split") ? Interlocked.Increment(ref open) : 0;
                mostOpen = Math.Max(mostOpen, now);
                if (path == "/split-one" && now > 1) path = "/busy";
                if (from > 0) resumes++;
                var head = path == "/redirect" ? "HTTP/1.1 302 Found\r\nLocation: /landed\r\nContent-Length: 0\r\n"
                    : path == "/toFile" ? "HTTP/1.1 302 Found\r\nLocation: file:///C:/Windows/win.ini\r\nContent-Length: 0\r\n"
                    : path == "/loop" ? "HTTP/1.1 302 Found\r\nLocation: /loop\r\nContent-Length: 0\r\n"
                    : path == "/404" ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n"
                    : (ranged ? "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes " + from + "-" + (to - 1) + "/" + data.Length : "HTTP/1.1 200 OK")
                      + "\r\nETag: " + etag + "\r\n" + (path == "/chunky" ? "" : "Content-Length: " + (to - from) + "\r\n");
                if (path.StartsWith("/split")) head += "Accept-Ranges: bytes\r\n";
                if (path == "/busy") head = "HTTP/1.1 503 Busy\r\nContent-Length: 0\r\n";
                if (path == "/evil") head += "Content-Disposition: attachment; filename=\"..\\..\\evil.exe\"\r\n";
                var bytes = Encoding.ASCII.GetBytes(head + "Connection: close\r\n\r\n");
                s.Write(bytes, 0, bytes.Length);
                if (path == "/404" || path == "/redirect" || path == "/toFile" || path == "/loop") return;
                if (path == "/busy") { Interlocked.Decrement(ref open); return; }
                try {
                for (int i = from; i < to; i += 50000)
                {
                    if (cut && i >= 1000000) return;
                    if (path == "/flaky" && i >= from + 1000000) { Interlocked.Increment(ref drops); return; }
                    if (path == "/split-flaky" && i >= from + 500000) return;
                    s.Write(data, i, Math.Min(50000, to - i));
                    if (path != "/fast") Thread.Sleep(10);
                }
                } finally { if (path.StartsWith("/split")) Interlocked.Decrement(ref open); }
            }
        }
        catch (IOException) { }
    }

    static void Check(string what, bool ok)
    {
        Console.WriteLine((ok ? "ok    " : "FAIL  ") + what);
        if (!ok) Environment.ExitCode = 1;
    }

    static bool Same(Download d) { return d.State == State.Done && File.ReadAllBytes(d.FilePath).SequenceEqual(data) && !File.Exists(d.PartPath); }

    static void PauseMidway(Download d)
    {
        d.Start();
        if (!SpinWait.SpinUntil(() => d.Received > 300000, 10000)) throw new Exception("never started: " + d.Error);
        d.Pause();
        d.Running.Wait();
    }

    static void Main()
    {
        new Random(1).NextBytes(data);
        var folder = Path.Combine(Path.GetTempPath(), "dl-test-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        new Thread(() => { while (true) { var c = listener.AcceptTcpClient(); new Thread(() => Serve(c)) { IsBackground = true }.Start(); } }) { IsBackground = true }.Start();
        ServicePointManager.DefaultConnectionLimit = 10;
        Download.RetryDelay = 10;
        Func<string, Download> make = p => new Download("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + p, folder);
        try
        {
            var d = make("/fast"); d.Start(); d.Running.Wait();
            Check("plain download " + d.Error, Same(d));
            var again = make("/fast"); again.Start(); again.Running.Wait();
            Check("same name does not overwrite", Same(again) && again.Name == "fast (1)");

            d = make("/slow.bin"); PauseMidway(d);
            Check("pause keeps partial file", d.State == State.Paused && File.Exists(d.PartPath) && d.Received < data.Length);
            d.Start(); d.Running.Wait();
            Check("resume continues with a range", Same(d) && resumes == 1);

            d = make("/norange"); PauseMidway(d); d.Start(); d.Running.Wait();
            Check("server without ranges restarts cleanly", Same(d));

            d = make("/changed"); PauseMidway(d);
            etag = "\"v2\""; new Random(2).NextBytes(data);
            d.Start(); d.Running.Wait();
            Check("file changed on server restarts cleanly", Same(d));

            cut = true; d = make("/cut"); d.Start(); d.Running.Wait();
            Check("dropped connection fails, never looks done", d.State == State.Failed && !File.Exists(d.FilePath));
            cut = false; d.Start(); d.Running.Wait();
            Check("retry after drop completes", Same(d) && resumes > 2);

            d = make("/flaky"); d.Start(); d.Running.Wait();
            Check("dropped connections retried by themselves", Same(d) && drops == 2);
            Download.RetryDelay = 60000;
            cut = true; d = make("/wait"); d.Start();
            Check("waiting is shown", SpinWait.SpinUntil(() => d.Detail.StartsWith("The connection was lost. Trying again"), 5000));
            d.Pause();
            Check("pause works while waiting", d.Running.Wait(1000) && d.State == State.Paused);
            cut = false; Download.RetryDelay = 10;

            d = make("/chunky"); d.Start(); d.Running.Wait();
            Check("unknown size", Same(d));
            d = make("/404"); d.Start(); d.Running.Wait();
            Check("404 fails with a clear message", d.State == State.Failed && d.Error == "File not found on the server." && !File.Exists(d.PartPath));
            d = make("/evil"); d.Start(); d.Running.Wait();
            Check("server name cannot escape folder", Same(d) && d.Name == "evil.exe");

            d = make("/gone"); PauseMidway(d); d.Discard().Wait();
            Check("cancel deletes partial file", !File.Exists(d.PartPath));

            var many = Enumerable.Range(0, 5).Select(i => make("/m" + i)).ToList();
            many.ForEach(x => x.Start());
            SpinWait.SpinUntil(() => many.Count(x => x.Received > 0) == 3, 5000);
            Check("three at a time", many.Count(x => x.State == State.Downloading) == 3 && many.Count(x => x.State == State.Queued) == 2);
            Task.WaitAll(many.Select(x => x.Running).ToArray());
            Check("queue drains", many.All(Same));

            d = make("/redirect"); d.Start(); d.Running.Wait();
            Check("redirect followed", Same(d) && d.Name == "landed");
            d = make("/toFile"); d.Start(); d.Running.Wait();
            Check("redirect to local file blocked", d.State == State.Failed && d.Error.StartsWith("Blocked"));
            d = make("/loop"); d.Start(); d.Running.Wait();
            Check("redirect loop stops", d.State == State.Failed);
            bool downgrade = false;
            try { Download.Redirect(new Uri("https://a.test/"), "http://a.test/x"); } catch (IOException) { downgrade = true; }
            Check("https to http redirect blocked", downgrade && Download.Redirect(new Uri("http://a.test/"), "https://b.test/x").Host == "b.test");

            d = make("/version.dll"); d.Start(); d.Running.Wait();
            Check("dll allowed in a normal folder", Same(d) && d.Name == "version.dll");
            Download.AppFolder = folder;
            d = make("/Downdraft.exe.config"); d.Start(); d.Running.Wait();
            Check("cannot plant files next to the app", Same(d) && d.Name == "Downdraft.exe.config.download");

            Check("auto-run file types defused", Download.SafeName("a.LNK") == "a.LNK.download" && Download.SafeName("desktop.ini") == "desktop.ini.download" && Download.SafeName("a.url. ") == "a.url.download");
            Check("hidden characters removed", Download.SafeName("photo\u202Egpj.exe") == "photogpj.exe" && Download.SafeName("a.ln\u200Bk") == "a.lnk.download");
            Download.SetLimit(1);
            var two = new[] { make("/l0"), make("/l1") };
            foreach (var x in two) x.Start();
            Thread.Sleep(300);
            Check("lower limit applies", two.Count(x => x.State == State.Downloading) == 1);
            Download.SetLimit(2);
            Check("raised limit applies", SpinWait.SpinUntil(() => two.All(x => x.State == State.Downloading), 3000));
            Task.WaitAll(two.Select(x => x.Running).ToArray());

            Check("unsafe names", Download.SafeName("CON.txt") == "_CON.txt" && Download.SafeName("a:b?.txt") == "a_b_.txt" && Download.SafeName("..") == "download");
            bool threw = false;
            try { new Download("file:///C:/x", folder); } catch (ArgumentException) { threw = true; }
            Check("only http and https", threw);

            var good = BitConverter.ToString(System.Security.Cryptography.SHA256.Create().ComputeHash(data)).Replace("-", "");
            int ended = 0; Download.Ended = x => ended++;
            d = make("/fast"); d.Start(); d.Running.Wait(); d.ToggleArchived();
            var stopped = make("/slow-stop"); PauseMidway(stopped);
            Check("end reported once, not for pauses", ended == 1);
            many[0].Verify(Download.FindHash("SHA256: " + good + " *m0")).Wait();
            Check("checksum matches", many[0].Checksum == "Checksum matches" && !many[0].IsBad);
            many[0].Verify(new string('0', 64)).Wait();
            Check("checksum mismatch flagged", many[0].IsBad && many[0].Detail.Contains("does NOT match"));
            Check("only full SHA-256 accepted", Download.FindHash(good + "0") == null && Download.FindHash(good.Substring(1)) == null);
            Check("dead server explained", Download.Explain(new WebException("x", WebExceptionStatus.NameResolutionFailure)).Temporary && !Download.Explain(new WebException("x", WebExceptionStatus.TrustFailure)).Temporary);

            Download.SplitSize = 1000000;
            Download.Connections = 4;
            d = make("/split"); d.Start(); d.Running.Wait();
            Check("split download " + mostOpen, Same(d) && mostOpen == 4);
            d = make("/split-saved"); PauseMidway(d);
            var json = new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(Download));
            var saved = new MemoryStream(); json.WriteObject(saved, d); saved.Position = 0;
            long had = d.Received;
            d = (Download)json.ReadObject(saved); d.Start(); d.Running.Wait();
            Check("split download resumes after a restart", Same(d) && had > 0 && d.Segments == null);
            d = make("/split-one"); d.Start(); d.Running.Wait();
            Check("server allowing one connection still works", Same(d));
            d = make("/split-flaky"); d.Start(); d.Running.Wait();
            Check("split download survives drops", Same(d));
            d = make("/split-liar"); d.Start(); d.Running.Wait();
            Check("server that ignores ranges falls back", Same(d));
            d = make("/split-changed"); PauseMidway(d); etag = "\"v3\""; new Random(3).NextBytes(data); d.Start(); d.Running.Wait();
            Check("split file changed on server restarts", Same(d));
            d = make("/split-gone"); PauseMidway(d); d.Discard().Wait();
            Check("split cancel deletes partial file", !File.Exists(d.PartPath));
            d = make("/end"); d.Start(); d.Running.Wait();
            many[0] = d; // the data changed above

            Check("Defender text decides", Scanner.ReadDefender(0, "Scanning  found no threats.") == Verdict.Clean && Scanner.ReadDefender(2, "Scanning  found 1 threats.") == Verdict.Threat
                && Scanner.ReadDefender(0, "Scanning  was skipped.") == Verdict.Failed && Scanner.ReadDefender(2, "") == Verdict.Failed);
            var defender = Scanner.Supported[0];
            if (defender.Exe != null)
            {
                Check("scanner signature accepted", Scanner.IsSignedBy(defender.Exe, "Microsoft Corporation"));
                Check("wrong publisher rejected", !Scanner.IsSignedBy(defender.Exe, "ESET"));
                Check("unsigned program rejected", !Scanner.IsSignedBy(System.Reflection.Assembly.GetExecutingAssembly().Location, "Microsoft Corporation"));
                var fake = Path.Combine(folder, "tampered.exe");
                var bytes = File.ReadAllBytes(defender.Exe); bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(fake, bytes);
                Check("tampered scanner rejected", !Scanner.IsSignedBy(fake, "Microsoft Corporation"));
                Check("real Defender scan", Scanner.Scan(defender, many[0].FilePath) == Verdict.Clean);
                Check("missing file is not clean", Scanner.Scan(defender, Path.Combine(folder, "found no threats.bin")) == Verdict.Failed);
            }
            else Console.WriteLine("skip  Defender is not installed");

            Download.AutoScan = true;
            Download.Engines = Scanner.Supported;
            var answers = new System.Collections.Generic.Dictionary<string, Verdict> { { "defender", Verdict.Clean }, { "eset", Verdict.Clean } };
            string seen = null;
            Download.Ask = (id, path) => { seen = path; return answers[id]; };
            d = make("/s1"); d.Start(); d.Running.Wait();
            Check("clean file kept, scanned before it is named", Same(d) && seen == d.PartPath && d.ScanResult.Contains("Defender and ESET"));
            answers["eset"] = Verdict.Failed;
            d = make("/chunky"); d.Start(); d.Running.Wait();
            Check("one failed engine blocks the file", d.State == State.Failed && !File.Exists(d.FilePath) && File.Exists(d.PartPath));
            answers["eset"] = Verdict.Clean; d.Start(); d.Running.Wait();
            Check("retry scans again", Same(d));
            answers["eset"] = Verdict.Threat;
            Check("rescan reports but does not delete", d.Rescan().Result == Verdict.Threat && File.Exists(d.FilePath) && d.Infected && d.IsDone);
            d.DeleteInfected();
            Check("confirmed delete", !File.Exists(d.FilePath) && d.IsFailed);
            d = make("/s2"); d.Start(); d.Running.Wait();
            Check("threat is deleted", d.State == State.Failed && !File.Exists(d.FilePath) && !File.Exists(d.PartPath));
            Download.Engines = new Engine[0]; d = make("/s3"); d.Start(); d.Running.Wait();
            Check("no engine never counts as clean", d.State == State.Failed && !File.Exists(d.FilePath));
        }
        finally { Directory.Delete(folder, true); }
    }
}
