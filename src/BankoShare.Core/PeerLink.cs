using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace BankoShare.Core;

/// <summary>
/// One authenticated, mutually pinned TLS connection to a paired device.
/// One reader, one writer and a heartbeat; every wait is bounded. Any failure closes the link.
/// </summary>
public sealed class PeerLink
{
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);
    private static readonly SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    private readonly TcpClient client;
    private readonly SslStream stream;
    private readonly Channel<Frame> outbound = Channel.CreateBounded<Frame>(new BoundedChannelOptions(4096)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    /// <summary>
    /// Heartbeats come every 500 ms even while nothing else is sent, so a longer silence means the network or the
    /// other computer held the traffic up: the pointer stutters there. Shorter stutters cannot be told apart from
    /// the user simply holding the mouse still.
    /// </summary>
    public static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(800);
    /// <summary>A write that takes this long means the other side or the network is not taking data.</summary>
    public static readonly TimeSpan SlowWrite = TimeSpan.FromMilliseconds(250);

    private readonly CancellationTokenSource life = new();
    private Action<PeerLink, Frame>? onFrame;
    private Action<PeerLink>? onClosed;
    private int closed;
    private long lastReceived = Environment.TickCount64;
    private string? closeReason;

    /// <summary>
    /// Raised on a link thread when traffic was held up: nothing arrived for a while, or a write took long. The
    /// text says what and how long. Set before <see cref="Start"/>.
    /// </summary>
    public Action<PeerLink, string>? Trouble { get; set; }

    /// <summary>Why the link closed when it failed (timeout, the other side closed it…); null when this side closed it.</summary>
    public string? CloseReason => Volatile.Read(ref closeReason);

    /// <summary>The paired device on the other end.</summary>
    public string PeerId { get; }
    /// <summary>The certificate it presented: <see cref="PeerId"/>, or its logon-screen helper's certificate.</summary>
    public string CertificateId { get; }
    public bool Initiator { get; }
    public IPAddress Address { get; }
    public bool IsClosed => Volatile.Read(ref closed) != 0;

    internal PeerLink(TcpClient client, SslStream stream, string peerId, bool initiator, string? certificateId = null)
    {
        this.client = client; this.stream = stream; PeerId = peerId; Initiator = initiator; CertificateId = certificateId ?? peerId;
        client.NoDelay = true;
        Address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4() ?? IPAddress.None;
    }

    /// <summary>
    /// Runs <paramref name="started"/> and then delivers <paramref name="initial"/> (a frame read during the
    /// handshake) before any later frame, so handlers see traffic in order.
    /// </summary>
    public void Start(Action<PeerLink, Frame> frameHandler, Action<PeerLink> closedHandler, Frame? initial = null, Action<PeerLink>? started = null)
    {
        onFrame = frameHandler; onClosed = closedHandler;
        try
        {
            started?.Invoke(this);
            if (initial is { } first) frameHandler(this, first);
        }
        catch { Close(); return; }
        // A caption button can run a modal loop until mouse-up. The mouse-up itself
        // arrives over this link, so neither direction may wait for the WPF dispatcher.
        _ = Task.Run(Run);
    }

    /// <summary>
    /// Never blocks. A full queue means the peer stopped reading, so the link is closed — on another
    /// thread, because callers (the input hook) may hold locks that close handlers also take.
    /// </summary>
    public bool TrySend(Frame frame)
    {
        if (IsClosed) return false;
        if (outbound.Writer.TryWrite(frame)) return true;
        Fail("gönderim kuyruğu doldu; karşı taraf veri almıyor");
        _ = Task.Run(Close);
        return false;
    }

    /// <summary>Keeps the first reason only: later failures are consequences of the first.</summary>
    private void Fail(string reason) => Interlocked.CompareExchange(ref closeReason, reason, null);

    private static string Describe(Exception e) => e switch
    {
        EndOfStreamException => "karşı taraf bağlantıyı kapattı",
        IOException { InnerException: SocketException s } => s.SocketErrorCode switch
        {
            SocketError.ConnectionReset or SocketError.ConnectionAborted => "karşı taraf bağlantıyı kesti",
            SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => "ağ bağlantısı yok",
            var code => "ağ hatası: " + code
        },
        InvalidDataException => "geçersiz veri geldi",
        AuthenticationException => "şifreleme hatası",
        _ => e.GetType().Name + ": " + e.Message
    };

    public void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        life.Cancel();
        outbound.Writer.TryComplete();
        stream.Dispose(); client.Dispose();
        onClosed?.Invoke(this);
    }

    private async Task Run()
    {
        var token = life.Token;
        Task[] loops = [ReadLoop(token), WriteLoop(token), HeartbeatLoop(token)];
        try { await Task.WhenAny(loops); } catch { }
        Close();
        try { await Task.WhenAll(loops); } catch { }
    }

    private async Task ReadLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(ReadTimeout);
                var frame = await Frame.ReadAsync(stream, deadline.Token);
                var now = Environment.TickCount64;
                var silence = now - Interlocked.Exchange(ref lastReceived, now);
                if (silence >= StallThreshold.TotalMilliseconds) Trouble?.Invoke(this, $"{silence / 1000.0:0.0} sn veri gelmedi");
                if (frame.Type != FrameType.Heartbeat) onFrame?.Invoke(this, frame);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { Fail($"{ReadTimeout.TotalSeconds:0} sn veri gelmedi"); throw; }
        catch (Exception e) when (!token.IsCancellationRequested) { Fail(Describe(e)); throw; }
    }

    private async Task WriteLoop(CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        List<Frame> batch = [];
        try
        {
            while (await outbound.Reader.WaitToReadAsync(token))
            {
                while (batch.Count < 512 && outbound.Reader.TryRead(out var f)) batch.Add(f);
                for (var i = 0; i < batch.Count; i++)
                    if (!(batch[i].IsMove && i + 1 < batch.Count && batch[i + 1].IsMove)) batch[i].WriteTo(buffer);
                batch.Clear();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(WriteTimeout);
                var started = Environment.TickCount64;
                await stream.WriteAsync(buffer.WrittenMemory, deadline.Token);
                await stream.FlushAsync(deadline.Token);
                var took = Environment.TickCount64 - started;
                if (took >= SlowWrite.TotalMilliseconds) Trouble?.Invoke(this, $"gönderim {took} ms sürdü");
                buffer.ResetWrittenCount();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { Fail($"gönderim {WriteTimeout.TotalSeconds:0} sn'de bitmedi"); throw; }
        catch (Exception e) when (!token.IsCancellationRequested) { Fail(Describe(e)); throw; }
    }

    private async Task HeartbeatLoop(CancellationToken token)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(token)) TrySend(Frame.Empty(FrameType.Heartbeat));
    }

    /// <summary>Client side of the TLS handshake. The server certificate must satisfy <paramref name="acceptServer"/>.</summary>
    public static async Task<(TcpClient Client, SslStream Stream, string PeerId)> ConnectAsync(
        IPEndPoint endpoint, DeviceIdentity self, Func<string, bool> acceptServer, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? ssl = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandshakeTimeout);
        try
        {
            await client.ConnectAsync(endpoint, deadline.Token);
            string? peerId = null;
            ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "BankoShare",
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                ClientCertificates = [self.Certificate],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => self.Certificate,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert == null) return false;
                    var id = DeviceIdentity.Fingerprint(cert);
                    if (id == self.Id || id == self.CertificateId || !acceptServer(id)) return false;
                    peerId = id; return true;
                }
            }, deadline.Token);
            return (client, ssl, peerId ?? throw new AuthenticationException("Sertifika doğrulanamadı."));
        }
        catch { ssl?.Dispose(); client.Dispose(); throw; }
    }

    /// <summary>Server side of the TLS handshake. Requires a client certificate; the caller decides whether it is trusted.</summary>
    public static async Task<(SslStream Stream, string PeerId)> AcceptAsync(TcpClient client, DeviceIdentity self, CancellationToken token)
    {
        var ssl = new SslStream(client.GetStream(), false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandshakeTimeout);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = self.Certificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Self-signed by design: trust comes from the pinned fingerprint checked by the caller.
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null
            }, deadline.Token);
            var id = DeviceIdentity.Fingerprint(ssl.RemoteCertificate ?? throw new AuthenticationException("İstemci sertifikası yok."));
            if (id == self.Id || id == self.CertificateId) throw new AuthenticationException("Kendine bağlantı.");
            return (ssl, id);
        }
        catch { ssl.Dispose(); throw; }
    }
}
