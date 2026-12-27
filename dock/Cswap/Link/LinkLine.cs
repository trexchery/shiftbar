// link.py's line, with one difference .NET forces: it has no TLS with a shared key. Each computer has one
// self-signed P-256 certificate instead; pairing puts both into the number the person compares and each side
// keeps the SHA-256 of the other's. The line is mutual TLS 1.2 or higher that accepts exactly that one
// certificate: no authority, no name and no date are looked at.
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>This computer's certificate with its private key, as long as it is needed.</summary>
internal sealed class LinkIdentity : IDisposable
{
    public string Fingerprint { get; }
    public X509Certificate2 Certificate { get; }
    private readonly Action? _end;

    private LinkIdentity(X509Certificate2 certificate, Action? end)
    {
        Certificate = certificate;
        Fingerprint = FingerprintOf(certificate);
        _end = end;
    }

    public static string FingerprintOf(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();

    /// <summary>A new certificate and its key: (certificate DER, PKCS#8), both base64. Nothing is put in any key store.</summary>
    public static (string Certificate, string Private) Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Shiftbar", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var made = request.Create(new X500DistinguishedName("CN=Shiftbar"), X509SignatureGenerator.CreateForECDsa(key),
            now.AddDays(-2), now.AddYears(100), serial);
        return (Convert.ToBase64String(made.RawData), Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
    }

    /// <summary>The certificate of links.json, ready for TLS. ClaudeSwitchError when the file does not hold one.</summary>
    public static LinkIdentity Open(string baseDir, JsonObject data)
    {
        try
        {
            var der = Convert.FromBase64String(data["cert"].Str() ?? throw new FormatException());
            var secret = Convert.FromBase64String(data["private"].Str() ?? throw new FormatException());
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(secret, out _);
            using var bare = new X509Certificate2(der);
            return OperatingSystem.IsWindows() ? OnWindows(baseDir, bare, key) : Elsewhere(bare, key);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            throw new ClaudeSwitchError("this computer's certificate for connected computers cannot be used");
        }
    }

    // macOS (and Linux): a certificate loaded from PKCS#12 without PersistKeySet keeps its key in a keychain of
    // this process's own, made with a password it knows and deleted with it; the person's keychain is never
    // opened, so nothing is asked.
    private static LinkIdentity Elsewhere(X509Certificate2 bare, ECDsa key)
    {
        using var whole = bare.CopyWithPrivateKey(key);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var loaded = new X509Certificate2(whole.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.DefaultKeySet);
        return new LinkIdentity(loaded, null);
    }

    public const string KeyPrefix = "Shiftbar-link-";

    // Windows: its TLS can use a key only through the key store (another process of the system does the
    // signing), so the key is there under a name of ours while this process needs it, and deleted after. A
    // lock beside its name says it is in use: what a killed process left is deleted the next time.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static LinkIdentity OnWindows(string baseDir, X509Certificate2 bare, ECDsa key)
    {
        var folder = Paths.Join(baseDir, "link-keys");
        FsUtil.MakeDirs(folder);
        SweepLeft(baseDir);
        var name = KeyPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var held = new FileLock(Paths.Join(folder, name + ".lock"), 1);
        if (!held.Acquire()) throw new ClaudeSwitchError("this computer's certificate for connected computers cannot be used");
        CngKey? stored = null;
        try
        {
            var parts = key.ExportParameters(true);
            var blob = new byte[8 + 96]; // BCRYPT_ECCKEY_BLOB: "ECS2", 32, X, Y, d
            BinaryPrimitives.WriteUInt32LittleEndian(blob, 0x32534345);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4), 32);
            parts.Q.X!.CopyTo(blob, 8);
            parts.Q.Y!.CopyTo(blob, 40);
            parts.D!.CopyTo(blob, 72);
            var how = new CngKeyCreationParameters();
            how.Parameters.Add(new CngProperty(CngKeyBlobFormat.EccPrivateBlob.Format, blob, CngPropertyOptions.None));
            stored = CngKey.Create(CngAlgorithm.ECDsaP256, name, how);
            using var signer = new ECDsaCng(stored);
            var loaded = bare.CopyWithPrivateKey(signer);
            var kept = stored;
            return new LinkIdentity(loaded, () => Remove(kept, held));
        }
        catch
        {
            if (stored is not null) Remove(stored, held);
            else held.Release();
            throw;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void Remove(CngKey key, FileLock held)
    {
        try { key.Delete(); }
        catch (CryptographicException) { return; } // the lock file stays, and it is tried again later
        held.Release();
        try { FsUtil.Unlink(held.LockPath); }
        catch (Exception e) when (Errors.IsOs(e)) { }
    }

    /// <summary>Windows: deletes the keys a killed process left behind. Cheap when there are none.</summary>
    public static void SweepLeft(string baseDir)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Paths.Join(baseDir, "link-keys");
        Sys.CheckPath(folder);
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.GetFiles(folder, KeyPrefix + "*.lock"))
        {
            var left = new FileLock(file, 0);
            try
            {
                if (!left.Acquire()) continue;
                var name = Path.GetFileNameWithoutExtension(file);
                if (CngKey.Exists(name)) CngKey.Open(name).Delete();
                left.Release();
                FsUtil.Unlink(file);
            }
            catch (Exception e) when (e is CryptographicException || Errors.IsOs(e)) { left.Release(); }
        }
    }

    public void Dispose()
    {
        Certificate.Dispose();
        _end?.Invoke();
    }
}

/// <summary>One connection: frames of a kind, a length and that many bytes.</summary>
internal class Line
{
    public const int Open = 1, In = 2, Out = 3, Err = 4, End = 5, Exit = 6, Ping = 7, Why = 8;
    public const int Big = 1 << 20;

    private readonly Socket? _socket;
    private readonly Stream? _stream;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private volatile bool _closing;

    /// <summary>Held while a connection that stands by is asked whether it is still there.</summary>
    public SemaphoreSlim Lock { get; } = new(1, 1);
    /// <summary>The certificate (SHA-256) it was opened with.</summary>
    public string? Key { get; set; }
    public TaskCompletionSource Taken = New(), Over = New();

    public static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Line(Socket socket, Stream stream)
    {
        _socket = socket;
        _stream = stream;
    }

    /// <summary>For a stand-in of a test.</summary>
    protected Line() { }

    public virtual bool Closing => _closing;

    /// <summary>Whether the other side has closed a connection nothing is expected from.</summary>
    public virtual bool Gone
    {
        get
        {
            try { return _closing || (_socket!.Poll(0, SelectMode.SelectRead) && _socket.Available == 0); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return true; }
        }
    }

    public virtual async Task Send(int kind, byte[]? data = null)
    {
        data ??= [];
        var frame = new byte[5 + data.Length];
        frame[0] = (byte)kind;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), (uint)data.Length);
        data.CopyTo(frame, 5);
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing) throw new IOException("the connection is closed");
            await _stream!.WriteAsync(frame).ConfigureAwait(false);
            await _stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException or NotSupportedException or SocketException)
        {
            throw new IOException("the connection is closed", e);
        }
        finally { _writing.Release(); }
    }

    public Task Tell(JsonObject what) => Send(Open, Encoding.UTF8.GetBytes(PyJson.Dumps(what)));

    /// <summary>(0, nothing) once the other side is gone.</summary>
    public virtual async Task<(int Kind, byte[] Data)> Next()
    {
        try
        {
            var head = new byte[5];
            await _stream!.ReadExactlyAsync(head).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(1));
            if (size > Big) return (0, []);
            var data = new byte[size];
            await _stream.ReadExactlyAsync(data).ConfigureAwait(false);
            return (head[0], data);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or NotSupportedException or SocketException
            or OperationCanceledException or AuthenticationException or System.ComponentModel.Win32Exception)
        {
            return (0, []);
        }
    }

    public async Task<JsonObject> Ask()
    {
        var (kind, data) = await Next();
        return (kind == Open ? PyJson.ParseObject(Encoding.UTF8.GetString(data)) : null) ?? new JsonObject();
    }

    /// <summary>Closes once what was sent is on its way.</summary>
    public virtual void Close()
    {
        if (_closing) return;
        _closing = true;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await _writing.WaitAsync(2000).ConfigureAwait(false))
                {
                    try
                    {
                        if (_stream is SslStream tls) await tls.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    finally { _writing.Release(); }
                    _socket!.Shutdown(SocketShutdown.Send);
                    // what the other side still sends is read away: closing on unread bytes would cut off our last ones
                    var rest = new byte[4096];
                    using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    while (await _socket.ReceiveAsync(rest, SocketFlags.None, soon.Token).ConfigureAwait(false) > 0) { }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException
                or OperationCanceledException or TimeoutException or NotSupportedException or System.ComponentModel.Win32Exception) { }
            Abort();
        });
    }

    /// <summary>Closes at once.</summary>
    public virtual void Abort()
    {
        _closing = true;
        _socket?.Dispose();
        try { _stream?.Dispose(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException or NotSupportedException) { }
    }

    // ---- making one ------------------------------------------------------------------------

    /// <summary>A computer that fell asleep or left is noticed within about a minute.</summary>
    private static void Awake(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.NoDelay = true;
        foreach (var (name, value) in new[]
                 {
                     (SocketOptionName.TcpKeepAliveTime, 20), (SocketOptionName.TcpKeepAliveInterval, 10), (SocketOptionName.TcpKeepAliveRetryCount, 4),
                 })
        {
            try { socket.SetSocketOption(SocketOptionLevel.Tcp, name, value); }
            catch (SocketException) { }
        }
    }

    // macOS's TLS knows nothing newer than 1.2
    private static SslProtocols Protocols => OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13;

    private static bool Failed(Exception e) => e is IOException or SocketException or AuthenticationException or OperationCanceledException
        or ObjectDisposedException or InvalidOperationException or CryptographicException or System.ComponentModel.Win32Exception;

    /// <summary>Connects to the computer whose certificate has the fingerprint; IOException when it is not reached or is another.</summary>
    public static async Task<Line> Dial(string address, int port, LinkIdentity mine, string theirs)
    {
        if (!Link.Near(address)) throw new IOException("not on this network");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        SslStream? tls = null;
        try
        {
            using var whole = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(address), port), whole.Token);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: false), false);
            using var shake = CancellationTokenSource.CreateLinkedTokenSource(whole.Token);
            shake.CancelAfter(TimeSpan.FromSeconds(8));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "shiftbar",
                ClientCertificates = [mine.Certificate],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => mine.Certificate,
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && LinkIdentity.FingerprintOf(certificate) == theirs,
            }, shake.Token);
            if (tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13)) throw new IOException("the line is not safe");
            Awake(socket);
            return new Line(socket, tls) { Key = theirs };
        }
        catch (Exception e) when (Failed(e))
        {
            socket.Dispose();
            tls?.Dispose();
            throw new IOException("it did not answer", e);
        }
    }

    /// <summary>
    /// The TLS side of an accepted connection, and who it is; null for whoever does not show a certificate that
    /// <paramref name="who"/> names.
    /// </summary>
    public static async Task<(Line Line, string Who)?> Welcome(Socket socket, LinkIdentity mine, Func<string, string?> who)
    {
        string? said = null, shown = null;
        var tls = new SslStream(new NetworkStream(socket, ownsSocket: false), false);
        try
        {
            using var shake = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = mine.Certificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    shown = certificate is null ? null : LinkIdentity.FingerprintOf(certificate);
                    said = shown is null ? null : who(shown);
                    return said is not null;
                },
            }, shake.Token);
            if (said is null || tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13)) throw new IOException("unknown");
            Awake(socket);
            return (new Line(socket, tls) { Key = shown }, said);
        }
        catch (Exception e) when (Failed(e))
        {
            socket.Dispose();
            tls.Dispose();
            return null;
        }
    }
}
