using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

/// Links sent from the browser extension. The browser starts this program as a messenger and only lets our
/// extension talk to it. The messenger passes the link to the open app through a pipe that is private to this
/// Windows user. No network port is opened, so websites have nothing to connect to.
static class Browser
{
    public const string Origin = "chrome-extension://fengffjefkhnaalfcipbfhmfkgmpaplc/";
    public const string HostName = "com.downdraft.app";
    const int MaxMessage = 16384;

    [DataContract] class Request { [DataMember(Name = "url")] public string Url { get; set; } }
    [DataContract] class Reply { [DataMember(Name = "ok")] public bool Ok; [DataMember(Name = "error")] public string Error; }

    static SecurityIdentifier Me { get { using (var id = WindowsIdentity.GetCurrent()) return id.User; } }
    static string PipeName { get { return "Downdraft-" + Me.Value; } }

    // ---- Messenger side

    public static void RunMessenger(string origin)
    {
        if (origin != Origin) return;
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        byte[] message;
        while ((message = ReadMessage(input)) != null)
        {
            var error = Forward(message);
            using (var reply = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(Reply)).WriteObject(reply, new Reply { Ok = error == "", Error = error });
                WriteMessage(output, reply.ToArray());
            }
        }
    }

    static string Forward(byte[] message)
    {
        try
        {
            var request = (Request)new DataContractJsonSerializer(typeof(Request)).ReadObject(new MemoryStream(message));
            using (var pipe = new NamedPipeClientStream(".", PipeName, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, PipeOptions.None, TokenImpersonationLevel.Identification, HandleInheritability.None))
            {
                pipe.Connect(2000);
                // Another user could have made a pipe with this name first to collect links.
                if (!Me.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) return "Could not reach Downdraft safely.";
                WriteMessage(pipe, Encoding.UTF8.GetBytes(request.Url ?? ""));
                return Encoding.UTF8.GetString(ReadMessage(pipe) ?? Encoding.UTF8.GetBytes("Downdraft did not answer."));
            }
        }
        catch (TimeoutException) { return "Downdraft is not open."; }
        catch (Exception) { return "Could not reach Downdraft."; }
    }

    // ---- App side

    /// Calls add for each link received. It returns "" or the reason the link was refused.
    public static void Listen(Func<string, string> add)
    {
        var access = new PipeSecurity();
        access.SetOwner(Me);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(Me, PipeAccessRights.FullControl, AccessControlType.Allow));
        new Thread(() =>
        {
            while (true)
            {
                NamedPipeServerStream pipe;
                try { pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, access); }
                catch (IOException) { return; } // a second copy with its own folder is already listening
                catch (UnauthorizedAccessException) { return; }
                using (pipe)
                {
                    try
                    {
                        pipe.WaitForConnection();
                        var link = ReadMessage(pipe);
                        if (link == null) continue;
                        WriteMessage(pipe, Encoding.UTF8.GetBytes(add(Encoding.UTF8.GetString(link))));
                        pipe.WaitForPipeDrain();
                    }
                    catch (IOException) { } // the messenger went away
                }
            }
        }) { IsBackground = true }.Start();
    }

    // ---- Both use the browser's format: a 4-byte length, then the bytes. Null at the end or if too long.

    static byte[] ReadMessage(Stream s)
    {
        var size = ReadExactly(s, 4);
        if (size == null) return null;
        int length = BitConverter.ToInt32(size, 0);
        return length < 0 || length > MaxMessage ? null : ReadExactly(s, length);
    }

    static byte[] ReadExactly(Stream s, int count)
    {
        var bytes = new byte[count];
        for (int n, at = 0; at < count; at += n)
            if ((n = s.Read(bytes, at, count - at)) == 0) return null;
        return bytes;
    }

    static void WriteMessage(Stream s, byte[] bytes)
    {
        var all = new byte[4 + bytes.Length];
        BitConverter.GetBytes(bytes.Length).CopyTo(all, 0);
        bytes.CopyTo(all, 4);
        s.Write(all, 0, all.Length);
        s.Flush();
    }
}
