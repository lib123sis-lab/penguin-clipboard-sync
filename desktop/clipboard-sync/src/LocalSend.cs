// SPDX-License-Identifier: LGPL-2.1-or-later
// LocalSend v2 compatible transport for the desktop client.
//
// The Android IME already speaks this protocol (data/localsend/*.kt). Implementing the same
// wire format here lets the phone and this program talk directly — no third-party app and no
// six-digit code: peers announce themselves over multicast and pin each other's certificate
// fingerprint on first contact.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace Penguin.ClipboardSync {
 internal static class LsJson {
  public static string Escape(string value) {
   if (value == null) return "null";
   var builder = new StringBuilder(value.Length + 8);
   builder.Append('"');
   foreach (char c in value) {
    switch (c) {
     case '"': builder.Append("\\\""); break;
     case '\\': builder.Append("\\\\"); break;
     case '\n': builder.Append("\\n"); break;
     case '\r': builder.Append("\\r"); break;
     case '\t': builder.Append("\\t"); break;
     default:
      if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
      else builder.Append(c);
      break;
    }
   }
   builder.Append('"');
   return builder.ToString();
  }

  public static object Parse(string text) {
   if (text == null) return null;
   int index = 0;
   object value = ParseValue(text, ref index);
   return value;
  }

  public static Dictionary<string, object> ParseObject(string text) {
   return Parse(text) as Dictionary<string, object>;
  }

  static object ParseValue(string text, ref int index) {
   SkipWhite(text, ref index);
   if (index >= text.Length) return null;
   char c = text[index];
   if (c == '{') return ParseObjectAt(text, ref index);
   if (c == '[') return ParseArray(text, ref index);
   if (c == '"') return ParseString(text, ref index);
   if (c == 't') { Match(text, ref index, "true"); return true; }
   if (c == 'f') { Match(text, ref index, "false"); return false; }
   if (c == 'n') { Match(text, ref index, "null"); return null; }
   return ParseNumber(text, ref index);
  }

  static Dictionary<string, object> ParseObjectAt(string text, ref int index) {
   var result = new Dictionary<string, object>(StringComparer.Ordinal);
   index++; // {
   while (true) {
    SkipWhite(text, ref index);
    if (index >= text.Length) return result;
    if (text[index] == '}') { index++; return result; }
    if (text[index] == ',') { index++; continue; }
    int before = index;
    string key = ParseString(text, ref index);
    SkipWhite(text, ref index);
    if (index < text.Length && text[index] == ':') index++;
    object value = ParseValue(text, ref index);
    if (key != null) result[key] = value;
    if (index == before) index++;
   }
  }

  static List<object> ParseArray(string text, ref int index) {
   var result = new List<object>();
   index++; // [
   while (true) {
    SkipWhite(text, ref index);
    if (index >= text.Length) return result;
    if (text[index] == ']') { index++; return result; }
    if (text[index] == ',') { index++; continue; }
    result.Add(ParseValue(text, ref index));
   }
  }

  static string ParseString(string text, ref int index) {
   SkipWhite(text, ref index);
   if (index >= text.Length || text[index] != '"') return null;
   index++;
   var builder = new StringBuilder();
   while (index < text.Length) {
    char c = text[index++];
    if (c == '"') break;
    if (c != '\\') { builder.Append(c); continue; }
    if (index >= text.Length) break;
    char escape = text[index++];
    switch (escape) {
     case 'n': builder.Append('\n'); break;
     case 'r': builder.Append('\r'); break;
     case 't': builder.Append('\t'); break;
     case 'b': builder.Append('\b'); break;
     case 'f': builder.Append('\f'); break;
     case 'u':
      if (index + 4 <= text.Length &&
          int.TryParse(text.Substring(index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code)) {
       builder.Append((char)code);
       index += 4;
      }
      break;
     default: builder.Append(escape); break;
    }
   }
   return builder.ToString();
  }

  static object ParseNumber(string text, ref int index) {
   int start = index;
   while (index < text.Length && "+-0123456789.eE".IndexOf(text[index]) >= 0) index++;
   if (start == index) return null;
   string raw = text.Substring(start, index - start);
   if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole)) return whole;
   if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double real)) return real;
   return null;
  }

  static bool Match(string text, ref int index, string token) {
   if (index + token.Length <= text.Length && string.CompareOrdinal(text, index, token, 0, token.Length) == 0) {
    index += token.Length;
    return token == "true";
   }
   index++;
   return false;
  }

  static void SkipWhite(string text, ref int index) {
   while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
  }

  public static string Str(Dictionary<string, object> map, string key) {
   if (map == null || !map.TryGetValue(key, out object value)) return null;
   return value as string;
  }

  public static long Long(Dictionary<string, object> map, string key, long fallback) {
   if (map == null || !map.TryGetValue(key, out object value)) return fallback;
   if (value is long whole) return whole;
   if (value is double real) return (long)real;
   if (value is string text && long.TryParse(text, out long parsed)) return parsed;
   return fallback;
  }

  public static bool Bool(Dictionary<string, object> map, string key, bool fallback) {
   if (map == null || !map.TryGetValue(key, out object value)) return fallback;
   if (value is bool flag) return flag;
   return fallback;
  }
 }

 internal sealed class LocalSendDevice {
  public const int DefaultPort = 53317;
  public const string MulticastAddress = "224.0.0.167";
  public const string ApiPrefix = "/api/localsend/v2";
  public const string ProtocolVersion = "2.1";

  public string Alias { get; set; } = "";
  public string Model { get; set; } = "";
  public string DeviceType { get; set; } = "desktop";
  public string Fingerprint { get; set; } = "";
  public int Port { get; set; } = DefaultPort;
  public string Host { get; set; } = "";
  public bool SupportsHotspotPairing { get; set; }

  public string ToJson() {
   var builder = new StringBuilder();
   builder.Append('{');
   builder.Append("\"alias\":").Append(LsJson.Escape(Alias)).Append(',');
   builder.Append("\"version\":").Append(LsJson.Escape(ProtocolVersion)).Append(',');
   builder.Append("\"deviceModel\":").Append(LsJson.Escape(Model)).Append(',');
   builder.Append("\"deviceType\":").Append(LsJson.Escape(DeviceType)).Append(',');
   builder.Append("\"fingerprint\":").Append(LsJson.Escape(Fingerprint)).Append(',');
   builder.Append("\"port\":").Append(Port.ToString(CultureInfo.InvariantCulture)).Append(',');
   builder.Append("\"protocol\":\"https\",");
   builder.Append("\"download\":false,");
   builder.Append("\"announce\":true");
   builder.Append('}');
   return builder.ToString();
  }

  public static LocalSendDevice FromJson(string text, string host) {
   var map = LsJson.ParseObject(text);
   if (map == null) return null;
   string fingerprint = LsJson.Str(map, "fingerprint");
   if (string.IsNullOrEmpty(fingerprint)) return null;
   return new LocalSendDevice {
    Alias = LsJson.Str(map, "alias") ?? "",
    Model = LsJson.Str(map, "deviceModel") ?? "",
    DeviceType = LsJson.Str(map, "deviceType") ?? "unknown",
    Fingerprint = fingerprint,
    SupportsHotspotPairing = map.TryGetValue("capabilities", out var values) && values is List<object> capabilities &&
        capabilities.Contains("penguin-hotspot-pair"),
    Port = (int)LsJson.Long(map, "port", DefaultPort),
    Host = host ?? ""
   };
  }
 }

 /// <summary>
 /// How clipboard text reaches one peer.
 ///
 /// Only an identified iPhone receives a text file. Never change delivery after a refusal.
 /// The peer type comes from deviceModel / deviceType, plus hostname and alias as a last resort,
 /// because some implementations only expose "iPhone" in the display name. Anything unidentifiable
 /// is treated as non-Apple.
 /// </summary>
 internal static class PeerPlatform {
  internal enum Delivery {
   TextEndpoint,
   TextFile
  }

  static readonly string[] AppleMarkers = { "iphone", "苹果手机", "蘋果手機" };

  internal static Delivery ClipboardDelivery(LocalSendDevice peer) {
   return IsIPhone(peer) ? Delivery.TextFile : Delivery.TextEndpoint;
  }

  internal static bool IsIPhone(LocalSendDevice peer) {
   if (peer == null) return false;
   if (IsIPhone(peer.Model)) return true;
   if (string.Equals(peer.DeviceType, "desktop", StringComparison.OrdinalIgnoreCase) ||
       string.Equals(peer.DeviceType, "tablet", StringComparison.OrdinalIgnoreCase)) return false;
   return IsIPhone(peer.DeviceType, peer.Host, peer.Alias);
  }

  internal static bool IsIPhone(params string[] signals) {
   foreach (string signal in signals) {
    if (string.IsNullOrWhiteSpace(signal)) continue;
    string value = signal.ToLowerInvariant();
    foreach (string marker in AppleMarkers) {
     if (value.Contains(marker)) return true;
    }
   }
   return false;
  }
 }

 internal sealed class LocalSendIdentity : IDisposable {
  public X509Certificate2 Certificate { get; }
  public string Fingerprint { get; }

  LocalSendIdentity(X509Certificate2 certificate) {
   Certificate = certificate;
   byte[] hash = SHA256.HashData(certificate.GetRawCertData());
   var builder = new StringBuilder(hash.Length * 2);
   foreach (byte b in hash) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
   Fingerprint = builder.ToString();
  }

  public static string FingerprintOf(byte[] raw) {
   byte[] hash = SHA256.HashData(raw);
   var builder = new StringBuilder(hash.Length * 2);
   foreach (byte b in hash) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
   return builder.ToString();
  }

  public static LocalSendIdentity LoadOrCreate(string directory, bool client = false) {
   Directory.CreateDirectory(directory);
   string path = Path.Combine(directory, "localsend.pfx");
   if (File.Exists(path)) {
    try {
     byte[] stored = File.ReadAllBytes(path);
     var loaded = new X509Certificate2(stored, "", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
     if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.Now.AddDays(1)) return new LocalSendIdentity(loaded);
    } catch (CryptographicException) { }
   }
   var created = Create(client);
   byte[] pfx = created.Export(X509ContentType.Pfx, "");
   File.WriteAllBytes(path, pfx);
   return new LocalSendIdentity(created);
  }

  static X509Certificate2 Create(bool client) {
   using var rsa = RSA.Create(2048);
   var request = new CertificateRequest("CN=PenguinClipboardSync", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
   request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
   request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
   var eku = new OidCollection { new Oid(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") };
   request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
   var san = new SubjectAlternativeNameBuilder();
   san.AddDnsName("penguin-localsend");
   san.AddIpAddress(IPAddress.Loopback);
   request.CertificateExtensions.Add(san.Build());
   X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
   // Re-import so the private key is usable by SslStream on Windows.
   return new X509Certificate2(certificate.Export(X509ContentType.Pfx, ""), "", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
  }

  public void Dispose() { Certificate?.Dispose(); }
 }

 internal sealed partial class LocalSendService : IDisposable {
  readonly object gate = new object();
  readonly Dictionary<string, LocalSendDevice> peers = new Dictionary<string, LocalSendDevice>(StringComparer.Ordinal);
  readonly Dictionary<string, long> seenAt = new Dictionary<string, long>(StringComparer.Ordinal);
  const long PeerLifetimeMs = 45000;
  readonly string receivedDirectory;
  volatile string name;
  internal void Rename(string value) {
   name = value;
   RefreshDiscovery();
  }
  LocalSendIdentity identity;
  readonly Lazy<LocalSendIdentity> clientIdentity;
  TcpListener listener;
  UdpClient discovery;
  Thread acceptThread;
  Thread announceThread;
  volatile bool running;
  // One service instance per activation. Closing it interrupts even blocked TLS reads.
  readonly CancellationTokenSource shutdown = new();
  internal CancellationToken Lifetime => shutdown.Token;
  readonly object discoveryGate = new object();
  volatile bool browsing;
  bool refreshRequested;
  bool announceRequested;
  internal void SetBrowsing(bool active) {
   lock (discoveryGate) {
    if (browsing == active) return;
    browsing = active;
    refreshRequested = announceRequested = active;
    Monitor.PulseAll(discoveryGate);
   }
  }
  int port = LocalSendDevice.DefaultPort;

  internal sealed record Offer(string Sender, string Host, string Text, (string Name, long Size)[] Files) {
   internal CancellationToken Lifetime { get; set; }
   internal int Refusal { get; set; } = 403;
   internal int ConfirmMs { get; set; } = 35000;
   internal string Sha256 { get; init; }
  }
  internal Func<Offer, bool> ConfirmReceive { get; set; }
  internal bool LoopbackOnly { get; init; }
  // Older clients only wait 40 s. Allow a longer prompt only when negotiated.
  static bool Confirmed(Request request, Stream stream, Offer offer, Func<Offer, bool> approve) {
   if(request.Headers.TryGetValue("X-Seesea-Confirm", out var value) && value=="90")
    offer.ConfirmMs=90000;
   if(approve(offer))return true;
   string error = offer.Refusal switch { 408 => "confirmation_timeout", 409 => "receiver_busy", _ => "declined" };
   Respond(stream, offer.Refusal, "{\"error\":" + LsJson.Escape(error) + "}");
   return false;
  }
  bool Approved(Offer offer) {
   offer.Lifetime = Lifetime;
   try { return running && ConfirmReceive?.Invoke(offer) == true && running; }
   catch (Exception) { return false; }
  }
  public event Action PeersChanged;
  public event Action<string> FileReceived;
  public event Action<string, double, bool?> ReceiveProgress;
  /// <summary>Per-file outcome (success/failure/cancel) for every received file.</summary>
  public event Action<FileOutcome> FileCompleted;
  /// <summary>Raised when a peer pushes clipboard text via the /text extension endpoint.</summary>
  public event Action<LocalSendDevice, string> TextReceived;
  public event Action<string> StatusChanged;

  /// <param name="port">HTTP port; tests pass a private port so they never share 53317 with a running app.</param>
  public LocalSendService(string stateDirectory, string name, string receivedDirectory, int port = LocalSendDevice.DefaultPort) {
   this.name = name;
   this.receivedDirectory = receivedDirectory;
   resumeSecret = new Lazy<byte[]>(() => ResumeSecret(Path.Combine(stateDirectory, "localsend", "resume-v1.key")));
   this.port = port;
   identity = LocalSendIdentity.LoadOrCreate(Path.Combine(stateDirectory, "localsend"));
   // Existing server certificates have only the serverAuth EKU. Keep the advertised fingerprint
   // stable, and load a separate client credential only for iPhones that require client auth.
   clientIdentity = new Lazy<LocalSendIdentity>(() =>
    LocalSendIdentity.LoadOrCreate(Path.Combine(stateDirectory, "localsend-client"), client: true));
  }

  public string Status { get; private set; } = "关闭";

  /// <summary>Fingerprint of the existing LocalSend identity; shared with discovery and sends.</summary>
  public string Fingerprint => identity?.Fingerprint ?? "";

  /// <summary>Port this endpoint actually bound to (53317 unless it was occupied).</summary>
  public int Port => port;

  public IReadOnlyList<LocalSendDevice> Peers {
   get { lock (gate) return new List<LocalSendDevice>(peers.Values); }
  }

  public void Start() {
   if (running) return;
   Lifetime.ThrowIfCancellationRequested();
   running = true;
   Directory.CreateDirectory(receivedDirectory);
   PruneCheckpoints();
   StartServer();
   if (LoopbackOnly) return;
   StartDiscovery();
   StartScan();
   // Wake the existing announcement loop on a route change, including when the tray
   // window is hidden. The periodic pass still handles missed notifications.
   try { NetworkChange.NetworkAddressChanged += AddressChanged; NetworkChange.NetworkAvailabilityChanged += AddressChanged; }
   catch (NetworkInformationException) { }
   SetStatus("运行中");
  }

  void AddressChanged(object sender, EventArgs args) {
   lock (discoveryGate) {
    if (!running || LoopbackOnly) return;
    announceRequested = true;
    Monitor.PulseAll(discoveryGate);
   }
  }

  public void Stop() {
   if (!running) return;
   running = false;
   if (!LoopbackOnly) {
    try { NetworkChange.NetworkAddressChanged -= AddressChanged; NetworkChange.NetworkAvailabilityChanged -= AddressChanged; }
    catch (NetworkInformationException) { }
   }
   try { listener?.Stop(); } catch (Exception) { }
   try { discovery?.Dispose(); } catch (Exception) { }
   listener = null;
   discovery = null;
   shutdown.Cancel();
   lock (discoveryGate) Monitor.PulseAll(discoveryGate);
   lock (gate) {
    peers.Clear();
    seenAt.Clear();
    foreach (var session in sessions.Values) session.Cancel(stopping: true);
    sessions.Clear();
   }
   SetStatus("关闭");
   PeersChanged?.Invoke();
  }

  void SetStatus(string status) {
   Status = status;
   StatusChanged?.Invoke(status);
  }

  LocalSendDevice Self() => new LocalSendDevice {
   Alias = name,
   Model = Environment.MachineName,
   DeviceType = "desktop",
   Fingerprint = identity.Fingerprint,
   Port = port,
   Host = ""
  };

  void StartServer() {
   listener = new TcpListener(LoopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
   listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
   try {
    listener.Start();
    port = ((IPEndPoint)listener.LocalEndpoint).Port;
   } catch (SocketException) {
    listener = new TcpListener(LoopbackOnly ? IPAddress.Loopback : IPAddress.Any, 0);
    listener.Start();
    port = ((IPEndPoint)listener.LocalEndpoint).Port;
   }
   acceptThread = new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "localsend-server" };
   acceptThread.Start();
  }

  void AcceptLoop(TcpListener server) {
   while (running) {
    TcpClient client;
    try { client = server.AcceptTcpClient(); }
    catch (Exception) { break; }
    ThreadPool.QueueUserWorkItem(_ => Handle(client));
   }
  }

  void Handle(TcpClient client) {
   using (client)
   using (Lifetime.Register(client.Dispose)) {
    try {
     if (!running) return;
     client.ReceiveTimeout = 60000;
     client.SendTimeout = 60000;
     using var ssl = new SslStream(client.GetStream(), false);
     ssl.AuthenticateAsServer(identity.Certificate, false, System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, false);
     if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1") Console.WriteLine("tls ok");
     var stream = ssl;
     string head = ReadHead(stream);
     if (head == null) return;
     var parsed = ParseHead(head);
     if (parsed == null) { Respond(stream, 400, "{}"); return; }
     var request = parsed.Value;
     if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
      Console.WriteLine($"req {request.Method} {request.Path} len={request.ContentLength}");
     request.RemoteHost = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
     Route(stream, request);
    } catch (Exception ex) {
     if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
      Console.WriteLine($"error {ex.GetType().Name}: {ex.Message}");
    }
   }
  }

  void Route(SslStream stream, Request request) {
   string path = request.Path;
   if (request.ContentLength < 0 || (path != LocalSendDevice.ApiPrefix + "/upload" && request.ContentLength > 2 * 1024 * 1024)) {
    Respond(stream, 413, "{}"); return;
   }
   if (request.Method == "GET" && path == LocalSendDevice.ApiPrefix + "/info") {
    Respond(stream, 200, Self().ToJson());
    return;
   }
   if (request.Method == "POST" && path == LocalSendDevice.ApiPrefix + "/register") {
    bool trace = Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1";
    string body = ReadBody(stream, request.ContentLength);
    if (trace) Console.WriteLine($"body ok {body.Length}");
    var device = LocalSendDevice.FromJson(body, request.RemoteHost);
    if (trace) Console.WriteLine("parsed " + (device == null ? "null" : device.Alias));
    if (device != null) { Register(device); }
    if (trace) Console.WriteLine("registered");
    Respond(stream, 200, Self().ToJson());
    if (trace) Console.WriteLine("responded");
    return;
   }
   if (request.Method == "POST" && path == LocalSendDevice.ApiPrefix + "/prepare-upload") {
    PrepareUpload(stream, request);
    return;
   }
   if (request.Method == "POST" && (path == LocalSendDevice.ApiPrefix + "/upload" || path == LocalSendDevice.ApiPrefix + "/resume")) {
    Upload(stream, request);
    return;
   }
   if (request.Method == "POST" && path == LocalSendDevice.ApiPrefix + "/text") {
    string body = ReadBody(stream, request.ContentLength);
    var map = LsJson.ParseObject(body);
    string text = map == null ? null : LsJson.Str(map, "text");
    if (!string.IsNullOrEmpty(text)) {
     if (Encoding.UTF8.GetByteCount(text) > MaxClipboardBytes || text.Contains('\0')) {
      Respond(stream, 413, "{}"); return;
     }
     LocalSendDevice sender = map.TryGetValue("info", out object metadata) && metadata is Dictionary<string,object> details
      ? LocalSendDevice.FromJson(LsJsonObject(details), request.RemoteHost) : null;
     foreach (var candidate in Peers) { if (candidate.Host == request.RemoteHost) { sender = candidate; break; } }
     if (sender == null) sender = new LocalSendDevice { Alias = request.RemoteHost, Host = request.RemoteHost, Fingerprint = "" };
     if (!Confirmed(request, stream, new Offer(sender.Alias, request.RemoteHost, text, Array.Empty<(string,long)>()), Approved)) return;
     if (!NotifyIncomingText(sender, text)) { Respond(stream, 503, "{}"); return; }
    } else { Respond(stream, 400, "{}"); return; }
    Respond(stream, 200, "{}");
    return;
   }
   if (request.Method == "POST" && path == LocalSendDevice.ApiPrefix + "/cancel") {
    string body = ReadBody(stream, request.ContentLength);
    string cancelledSession = request.Query.TryGetValue("sessionId", out string querySession) ? querySession : null;
    if (string.IsNullOrEmpty(cancelledSession)) {
     var cancelMap = LsJson.ParseObject(body ?? "");
     if (cancelMap != null) cancelledSession = LsJson.Str(cancelMap, "sessionId");
    }
    if (!string.IsNullOrEmpty(cancelledSession)) {
     // Serialize cancellation with the final rename. Never log the session credential.
     var skipped = new List<FileOutcome>();
     lock (gate) {
      if (sessions.TryGetValue(cancelledSession, out var cancelled) && cancelled.Host == request.RemoteHost && !cancelled.Cancelled) {
       cancelled.Cancel();
       // Claimed transfers publish their own outcome after closing the stream.
       foreach (var entry in cancelled.Files.ToArray()) {
        var file = entry.Value;
        if (file.Token == null) continue;
        cancelled.Files.Remove(entry.Key);
        skipped.Add(new FileOutcome {
         FileName = file.FileName, Path = "", Bytes = file.Offset, DurationMs = 0,
         Status = FileOutcomeStatus.Cancelled, Reason = "已取消", LocalSha256 = "",
         PeerSha256 = file.Sha256 ?? "", PeerAlias = cancelled.SenderAlias ?? request.RemoteHost
        });
       }
       if (cancelled.Files.Count == 0) sessions.Remove(cancelledSession);
      }
     }
     foreach (var item in skipped) {
      try { FileCompleted?.Invoke(item); }
      catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
     }
    }
    Respond(stream, 200, "{}");
    return;
   }
   Respond(stream, 404, "{}");
  }

  // Approval and session tokens are never persisted. Only this installation's random
  // secret and uncommitted file bytes survive a restart. Legacy peers ignore the fields.
  readonly Lazy<byte[]> resumeSecret;
  static byte[] ResumeSecret(string path) {
   try {
    if (!File.Exists(path)) {
     using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
     output.Write(RandomNumberGenerator.GetBytes(32));
    }
    return new FileInfo(path).Length == 32 ? File.ReadAllBytes(path) : null;
   } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
  }

  internal string ResumeKey(string peer, string hash) {
   if (FileDigest.Normalize(peer).Length != 64 || hash?.Length != 64 || resumeSecret.Value == null) return "";
   return FileDigest.ToHex(HMACSHA256.HashData(resumeSecret.Value,
    Encoding.UTF8.GetBytes("Seesea-resume-v1/" + peer + "/" + hash)));
  }

  static string Prefix(string path, long count, Func<bool> cancelled = null) {
   using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
   using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
   byte[] data = new byte[65536];
   while (count > 0) {
    if (cancelled?.Invoke() == true) throw new OperationCanceledException();
    int read = input.Read(data, 0, (int)Math.Min(data.Length, count));
    if (read <= 0) throw new EndOfStreamException();
    hash.AppendData(data, 0, read);
    count -= read;
   }
   return FileDigest.ToHex(hash.GetHashAndReset());
  }

  string CheckpointDirectory() {
   string path = Path.GetFullPath(Path.Combine(receivedDirectory, ".seesea-resume-v1"));
   var dir = Directory.CreateDirectory(path);
   if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid checkpoint directory");
   if ((dir.Attributes & FileAttributes.Hidden) == 0) dir.Attributes |= FileAttributes.Hidden;
   return path;
  }

  internal string CheckpointPath(string sender, string key, string hash, long size, string name) {
   if (size < 1048576 || FileDigest.Normalize(sender).Length != 64 ||
       key?.Length != 64 || hash?.Length != 64) return null;
   string id = string.Join("/", Fingerprint, sender, key, hash, size.ToString(CultureInfo.InvariantCulture), name);
   return Path.Combine(CheckpointDirectory(), FileDigest.ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".part");
  }

  void PruneCheckpoints() {
   try {
    if (!Directory.Exists(Path.Combine(receivedDirectory, ".seesea-resume-v1"))) return;
    foreach (var file in new DirectoryInfo(CheckpointDirectory()).EnumerateFiles("*.part")) {
     if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Name.Length != 69 ||
         FileDigest.Normalize(Path.GetFileNameWithoutExtension(file.Name)).Length != 64) continue;
     var age = DateTime.UtcNow - file.LastWriteTimeUtc;
     if (age < TimeSpan.Zero || age > TimeSpan.FromDays(1)) {
      try { file.Delete(); } catch (IOException) { } // Active writes are opened exclusively.
     }
    }
   } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
  }

  sealed class PendingFile {
   public string Id;
   public string FileName;
   public long Size;
   public string Token;
   public string Partial;
   public string ResumeKey;
   public string Checkpoint;
   public long Offset;
   /// <summary>Optional SHA-256 announced in prepare-upload (LocalSend 2.1 FileDto.sha256).</summary>
   public string Sha256;
  }

  sealed class Session {
   public string Id;
   public string SenderAlias = "";
   public string Host = "";
   /// <summary>Set when the sender calls /cancel; the upload loop stops and deletes the ".part" file.</summary>
   public volatile bool Cancelled;
   public void Cancel(bool stopping = false) {
    Cancelled = true;
    foreach (var pending in Files.Values) {
     if (pending.Token != null && pending.Partial != null && !(stopping && pending.Checkpoint != null)) {
      try { File.Delete(pending.Partial); } catch (Exception) { }
     }
    }
   }
   public long LastActivity = Environment.TickCount64;
   public readonly Dictionary<string, PendingFile> Files = new Dictionary<string, PendingFile>(StringComparer.Ordinal);
  }
  readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>(StringComparer.Ordinal);

  // Reclaim abandoned approvals without a polling timer. A claimed file (null token)
  // is still streaming and must never expire during a long transfer.
  internal static bool Expired(long elapsedMs, bool streaming) =>
   !streaming && elapsedMs >= 5 * 60_000;
  void PruneApprovals() {
   long now = Environment.TickCount64;
   foreach (var id in sessions.Where(s => Expired(now - s.Value.LastActivity,
     s.Value.Files.Values.Any(f => f.Token == null))).Select(s => s.Key).ToArray())
    sessions.Remove(id);
  }

  // A closed or disposed window cannot veto a transfer that the user already approved.
  // TextReceived still has to succeed: it is the destination itself, not a progress observer.
  void ReportReceiveProgress(string tag, double progress, bool? success) {
   try { ReceiveProgress?.Invoke(tag, progress, success); }
   catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
  }

  bool NotifyIncomingText(LocalSendDevice sender, string text) {
   string tag = Guid.NewGuid().ToString("N");
   ReportReceiveProgress(tag, 0, null);
   bool delivered = false;
   try {
    var receive = TextReceived;
    if (receive == null) return false;
    receive(sender, text);
    return delivered = true;
   } catch (Exception) {
    return false;
   } finally {
    ReportReceiveProgress(tag, 1, delivered);
   }
  }

  void PrepareUpload(SslStream stream, Request request) {
   // Older Penguin clients supplied the recipient fingerprint as a query parameter.
   request.Query.TryGetValue("pin", out string pin);
   pin = (pin ?? "").Replace(":", "").Replace("-", "").Trim();
   if (pin.Length > 0 && !string.Equals(pin, Fingerprint, StringComparison.OrdinalIgnoreCase)) {
    if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1") Console.WriteLine("prepare-upload rejected: bad pin");
    Respond(stream, 403, "{}");
    return;
   }
   string body = ReadBody(stream, request.ContentLength);
   var map = LsJson.ParseObject(body);
   if (map == null) { Respond(stream, 400, "{}"); return; }
   if (map.TryGetValue("files", out object offered) && offered is Dictionary<string, object> messageFiles &&
       messageFiles.Count == 1 && messageFiles.Values.FirstOrDefault() is Dictionary<string, object> message) {
    string fileType = LsJson.Str(message, "fileType");
    string preview = LsJson.Str(message, "preview");
    if ((fileType == "text" || string.Equals(fileType, "text/plain", StringComparison.OrdinalIgnoreCase)) &&
        preview != null && preview.Length <= MaxInlineMessageBytes &&
        Encoding.UTF8.GetByteCount(preview) is int size && size > 0 && size <= MaxInlineMessageBytes &&
        LsJson.Long(message, "size", -1) == size) {
     var sender = map.TryGetValue("info", out object infoValue) && infoValue is Dictionary<string, object> inlineInfo
       ? LocalSendDevice.FromJson(LsJsonObject(inlineInfo), request.RemoteHost) : null;
     if (!Confirmed(request, stream, new Offer(sender?.Alias ?? request.RemoteHost, request.RemoteHost, preview, Array.Empty<(string,long)>()), Approved)) return;
     if (sender != null) Register(sender);
     if (!NotifyIncomingText(sender, preview)) { Respond(stream, 503, "{}"); return; }
     Respond(stream, 204, "");
     return;
    }
   }
   string senderFingerprint = "";
   var session = new Session { Id = Guid.NewGuid().ToString(), SenderAlias = request.RemoteHost, Host = request.RemoteHost };
   if (map.TryGetValue("info", out object info) && info is Dictionary<string, object> infoMap) {
    var device = LocalSendDevice.FromJson(LsJsonObject(infoMap), request.RemoteHost);
    if (device != null) {
     Register(device);
     senderFingerprint = FileDigest.Normalize(device.Fingerprint);
     session.SenderAlias = string.IsNullOrEmpty(device.Alias) ? request.RemoteHost : device.Alias;
    }
   }
   if (map.TryGetValue("files", out object files) && files is Dictionary<string, object> fileMap) {
    foreach (var pair in fileMap) {
     if (!(pair.Value is Dictionary<string, object> entry)) continue;
     string id = LsJson.Str(entry, "id") ?? pair.Key;
     session.Files[id] = new PendingFile {
      Id = id,
      FileName = LsJson.Str(entry, "fileName") ?? "file",
      Size = LsJson.Long(entry, "size", 0),
      Token = Guid.NewGuid().ToString(),
      ResumeKey = FileDigest.Normalize(LsJson.Str(entry, "seeseaKey")),
      Sha256 = FileDigest.Normalize(LsJson.Str(entry, "sha256"))
     };
    }
   }
   if (session.Files.Count == 0) { Respond(stream, 204, ""); return; }
   var offeredFiles = session.Files.Values.Select(file => (Name: file.FileName, Size: file.Size)).ToArray();
   if (offeredFiles.Any(file => file.Size < 0)) { Respond(stream, 400, "{}"); return; }
   var offer = new Offer(session.SenderAlias, request.RemoteHost, null, offeredFiles) {
    Sha256 = session.Files.Count == 1 ? session.Files.Values.First().Sha256 : null
   };
   if (!Confirmed(request, stream, offer, Approved)) return;
   PruneCheckpoints();
   var checks = new Dictionary<string, object>();
   foreach (var item in session.Files.Values) {
    try {
     string path = CheckpointPath(senderFingerprint, item.ResumeKey, item.Sha256, item.Size, item.FileName);
     if (path == null) continue;
     var infoFile = new FileInfo(path);
     if (infoFile.Exists && (infoFile.Attributes & FileAttributes.ReparsePoint) != 0) continue;
     item.Checkpoint = path;
     if (!infoFile.Exists || infoFile.Length <= 0 || infoFile.Length >= item.Size) continue;
     long count = infoFile.Length;
     checks[item.Id] = new Dictionary<string, object> { ["offset"] = count, ["prefix"] = Prefix(path, count) };
     item.Partial = path;
     item.Offset = count;
    } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) {
     item.Checkpoint = null;
    }
   }
   lock (gate) {
    if (!running) return;
    PruneApprovals();
    session.LastActivity = Environment.TickCount64;
    sessions[session.Id] = session;
   }
   var builder = new StringBuilder();
   builder.Append("{\"seeseaResume\":true,\"sessionId\":").Append(LsJson.Escape(session.Id)).Append(",\"files\":{");
   bool first = true;
   foreach (var pending in session.Files.Values) {
    if (!first) builder.Append(',');
    first = false;
    builder.Append(LsJson.Escape(pending.Id)).Append(":{")
     .Append("\"id\":").Append(LsJson.Escape(pending.Id)).Append(',')
     .Append("\"fileName\":").Append(LsJson.Escape(pending.FileName)).Append(',')
     .Append("\"size\":").Append(pending.Size.ToString(CultureInfo.InvariantCulture)).Append(',')
     .Append("\"token\":").Append(LsJson.Escape(pending.Token)).Append('}');
   }
   builder.Append('}');
   if (checks.Count > 0) builder.Append(",\"seeseaCheckpoints\":").Append(LsJsonObject(checks));
   builder.Append('}');
   Respond(stream, 200, builder.ToString());
  }

  static string LsJsonObject(Dictionary<string, object> map) {
   var builder = new StringBuilder();
   builder.Append('{');
   bool first = true;
   foreach (var pair in map) {
    if (!first) builder.Append(',');
    first = false;
    builder.Append(LsJson.Escape(pair.Key)).Append(':');
    if (pair.Value is string text) builder.Append(LsJson.Escape(text));
    else if (pair.Value is bool flag) builder.Append(flag ? "true" : "false");
    else if (pair.Value is long whole) builder.Append(whole.ToString(CultureInfo.InvariantCulture));
    else if (pair.Value is double real) builder.Append(real.ToString(CultureInfo.InvariantCulture));
    else if (pair.Value is Dictionary<string, object> nested) builder.Append(LsJsonObject(nested));
    else builder.Append("null");
   }
   builder.Append('}');
   return builder.ToString();
  }

  // The peer may send the HTTP body in a separate TLS record. Closing with unread
  // data resets the socket on Windows, masking a valid refusal as a network failure.
  // Never drain a large upload or block other sessions while waiting on the peer.
  static void RefuseUpload(SslStream stream, long length) {
   Respond(stream, 403, "{}");
   if (length <= 0 || length > 64 * 1024) return;
   using var limit = new CancellationTokenSource(350);
   var buffer = new byte[4096];
   try {
    while (length > 0) {
     int n = stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), limit.Token)
        .AsTask().GetAwaiter().GetResult();
     if (n == 0) break;
     length -= n;
    }
   } catch (OperationCanceledException) { }
     catch (IOException) { }
  }

  void Upload(SslStream stream, Request request) {
   if (!request.Query.TryGetValue("sessionId", out string sessionId) ||
       !request.Query.TryGetValue("fileId", out string fileId) ||
       !request.Query.TryGetValue("token", out string token)) { RefuseUpload(stream, request.ContentLength); return; }
   Session session;
   PendingFile pending = null;
   string resumeOffset = null;
   lock (gate) {
    PruneApprovals();
    sessions.TryGetValue(sessionId, out session);
    if (session != null && session.Host == request.RemoteHost && !session.Cancelled &&
        session.Files.TryGetValue(fileId, out var file) && file.Token != null && file.Token == token) {
     if (request.Path == LocalSendDevice.ApiPrefix + "/resume") {
      resumeOffset = file.Offset.ToString(CultureInfo.InvariantCulture);
     } else {
      request.Query.TryGetValue("offset", out var at);
      long offset = file.Checkpoint != null && at == "0" ? 0 : file.Offset;
      if (request.ContentLength == file.Size - offset &&
          ((offset == 0 && at == null) || at == offset.ToString(CultureInfo.InvariantCulture))) {
       pending = file;
       pending.Offset = offset;
       pending.Token = null;
      }
     }
    }
   }
   if (resumeOffset != null) { Respond(stream, 200, resumeOffset); return; }
   if (pending == null) { RefuseUpload(stream, request.ContentLength); return; }
   string progressTag = sessionId + "/" + fileId;
   long startedAt = Environment.TickCount64;
   bool interrupted = false, retained = false;
   long received = pending.Offset;
   string target = "";
   string temp = "";
   bool ownsTemp = false;
   string localHash = "";
   string reason = "";
   FileOutcomeStatus status = FileOutcomeStatus.Success;
   ReportReceiveProgress(progressTag, 0, null);
   try {
    target = UniqueTarget(pending.FileName);
    temp = pending.Checkpoint ?? pending.Partial ?? Path.Combine(Path.GetDirectoryName(target), Guid.NewGuid().ToString("N") + ".part");
    if (pending.Checkpoint != null && (CheckpointDirectory() != Path.GetDirectoryName(temp) ||
        (File.Exists(temp) && (File.GetAttributes(temp) & FileAttributes.ReparsePoint) != 0)))
     throw new IOException("Invalid checkpoint");
    var mode = received > 0 ? FileMode.Open : pending.Checkpoint != null ? FileMode.Create : FileMode.CreateNew;
    using (var output = new FileStream(temp, mode, FileAccess.ReadWrite, FileShare.None)) {
     ownsTemp = true;
     using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
     byte[] buffer = new byte[64 * 1024];
     if (output.Length != received) throw new IOException("Invalid checkpoint");
     while (output.Position < received) {
      int count = output.Read(buffer, 0, buffer.Length);
      if (count <= 0 || session.Cancelled) throw new IOException("Checkpoint unavailable");
      hash.AppendData(buffer, 0, count);
     }
     long lastUpdate = startedAt;
     while (received < pending.Size) {
      if (session.Cancelled) {
       status = FileOutcomeStatus.Cancelled;
       reason = "发送端取消了传输（已收到 " + received.ToString(CultureInfo.InvariantCulture) + "/" + pending.Size.ToString(CultureInfo.InvariantCulture) + " 字节），临时文件已删除。";
       break;
      }
      int want = (int)Math.Min(buffer.Length, pending.Size - received);
      int read;
      try {
       read = stream.Read(buffer, 0, want);
      } catch (IOException error) {
       status = FileOutcomeStatus.Failed;
       interrupted = true;
       reason = "连接中断，已收到 " + received.ToString(CultureInfo.InvariantCulture) + "/" + pending.Size.ToString(CultureInfo.InvariantCulture) + " 字节。" + error.Message;
       break;
      }
      if (read <= 0) {
       status = FileOutcomeStatus.Failed;
       interrupted = true;
       reason = "发送端提前断开，已收到 " + received.ToString(CultureInfo.InvariantCulture) + "/" + pending.Size.ToString(CultureInfo.InvariantCulture) + " 字节。";
       break;
      }
      output.Write(buffer, 0, read);
      hash.AppendData(buffer, 0, read);
      received += read;
      long now = Environment.TickCount64;
      if (received == pending.Size || now - lastUpdate >= 250) {
       lastUpdate = now;
       ReportReceiveProgress(progressTag, pending.Size == 0 ? 1 : (double)received / pending.Size, null);
      }
     }
     localHash = FileDigest.ToHex(hash.GetHashAndReset());
    }
    if (status == FileOutcomeStatus.Success && received != pending.Size) {
     status = FileOutcomeStatus.Failed;
     reason = "字节数不一致：收到 " + received.ToString(CultureInfo.InvariantCulture) + " / 期望 " + pending.Size.ToString(CultureInfo.InvariantCulture) + "。";
    }
    if (status == FileOutcomeStatus.Success && !string.IsNullOrEmpty(pending.Sha256) &&
        !string.Equals(pending.Sha256, localHash, StringComparison.OrdinalIgnoreCase)) {
     // The sender told us what it sent; a mismatch means the bytes on disk are not the file it
     // meant, so the received copy is dropped instead of renamed into place.
     status = FileOutcomeStatus.Failed;
     reason = "哈希不一致：发送端 " + FileDigest.Short(pending.Sha256) + "，本机 " + FileDigest.Short(localHash) + "，已删除接收到的文件。";
    }
    if (status == FileOutcomeStatus.Success) {
     // Verify what actually reached the disk before renaming, so a short write can never be
     // reported as success and an existing file is never overwritten.
     var written = new FileInfo(temp);
     if (!written.Exists || written.Length != pending.Size) {
      status = FileOutcomeStatus.Failed;
      reason = "临时文件字节数不一致：" + (written.Exists ? written.Length.ToString(CultureInfo.InvariantCulture) : "文件缺失") + " / 期望 " + pending.Size.ToString(CultureInfo.InvariantCulture) + "。";
     } else {
      lock (gate) {
       if (!running || session.Cancelled) throw new OperationCanceledException();
       target = MoveToFinal(temp, target);
       temp = "";
      }
     }
    }
   } catch (Exception error) {
    status = FileOutcomeStatus.Failed;
    reason = "写入失败。" + error.GetType().Name + "：" + error.Message;
   } finally {
    if (status != FileOutcomeStatus.Success && (session.Cancelled || !running)) {
     status = FileOutcomeStatus.Cancelled;
     reason = running ? "发送端已取消。" : "已关闭多端互联。";
    }
    if (interrupted && ownsTemp && received > 0 && received < pending.Size &&
        pending.Sha256?.Length == 64 && request.Query.TryGetValue("offset", out var start) && start == pending.Offset.ToString(CultureInfo.InvariantCulture)) {
     lock (gate) {
      if (running && !session.Cancelled && sessions.ContainsKey(session.Id)) {
       pending.Partial = temp;
       pending.Offset = received;
       pending.Token = token;
       retained = true;
       session.LastActivity = Environment.TickCount64;
       System.Threading.Tasks.Task.Delay(45000).ContinueWith(_ => {
        lock (gate) {
         if (pending.Token == null || pending.Offset != received) return;
         session.Files.Remove(fileId);
         if (session.Files.Count == 0) sessions.Remove(session.Id);
         if (pending.Checkpoint == null) try { File.Delete(temp); } catch (Exception) { }
        }
       });
      }
     }
    }
    if (!retained && ownsTemp && status != FileOutcomeStatus.Success && temp.Length > 0 &&
        !(!running && pending.Checkpoint != null && received > 0 && received < pending.Size)) {
     try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
    }
    ReportReceiveProgress(progressTag, status == FileOutcomeStatus.Success ? 1 : 0, status == FileOutcomeStatus.Success);
   }
   if (retained) { SafeRespond(stream, 500, "{}"); return; }
   var outcome = new FileOutcome {
    FileName = pending.FileName,
    Path = status == FileOutcomeStatus.Success ? target : "",
    Bytes = received,
    DurationMs = Environment.TickCount64 - startedAt,
    Status = status,
    Reason = reason,
    LocalSha256 = localHash,
    PeerSha256 = pending.Sha256 ?? "",
    PeerAlias = session.SenderAlias ?? request.RemoteHost
   };
   lock (gate) {
    session.LastActivity = Environment.TickCount64;
    session.Files.Remove(fileId);
    if (session.Files.Count == 0) sessions.Remove(session.Id);
   }
   if (status == FileOutcomeStatus.Success) {
    SafeRespond(stream, 200, "{\"sessionId\":" + LsJson.Escape(sessionId) + "}");
    try { FileReceived?.Invoke(target); }
    catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
   } else {
    // A retry must request fresh consent. Answer
    // honestly so its own per-file list shows the failure instead of a silent success.
    SafeRespond(stream, status == FileOutcomeStatus.Cancelled ? 409 : 500, "{}");
   }
   FileCompleted?.Invoke(outcome);
  }

  /// <summary>The sender may already be gone; a broken socket must not hide the per-file result.</summary>
  void SafeRespond(Stream stream, int code, string body) {
   try { Respond(stream, code, body); } catch (Exception) { }
  }


  string UniqueTarget(string fileName) {
   // Group one day's incoming files so the receive folder stays readable.
   string day = Path.Combine(receivedDirectory, DateTime.Now.ToString("yyyy-MM-dd"));
   Directory.CreateDirectory(day);
   return UniqueTargetIn(day, fileName);
  }

  /// <summary>First free "name.ext", "name (1).ext", "name (2).ext"… inside <paramref name="directory"/>.</summary>
  internal static string UniqueTargetIn(string directory, string fileName) {
   string safe = (fileName ?? "file").Replace('/', '_').Replace('\\', '_').Trim();
   foreach (char invalid in Path.GetInvalidFileNameChars()) safe = safe.Replace(invalid, '_');
   safe = safe.TrimEnd('.', ' ');
   if (safe.Length == 0) safe = "received.bin";
   if (System.Text.RegularExpressions.Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
    safe = "_" + safe;
   // Leave room for collision suffixes without splitting UTF-16 surrogate pairs.
   if (safe.Length > 240) {
    string extension = Path.GetExtension(safe);
    if (extension.Length > 32) extension = "";
    int end = 240 - extension.Length;
    if (char.IsHighSurrogate(safe[end - 1])) end--;
    safe = safe.Substring(0, end).TrimEnd('.', ' ') + extension;
   }
   string candidate = Path.Combine(directory, safe);
   string stem = Path.GetFileNameWithoutExtension(safe);
   string suffix = Path.GetExtension(safe);
   int index = 1;
   while (File.Exists(candidate) || Directory.Exists(candidate)) candidate = Path.Combine(directory, stem + " (" + index++ + ")" + suffix);
   return candidate;
  }

  /// <summary>Rename the verified ".part" file into place without ever overwriting a file that appeared meanwhile.</summary>
  internal static string MoveToFinal(string temp, string target) {
   string candidate = target;
   for (int attempt = 0; attempt < 64; attempt++) {
    try {
     File.Move(temp, candidate);
     return candidate;
    } catch (IOException) {
     if (!File.Exists(candidate) && !Directory.Exists(candidate)) throw;
     candidate = NextName(candidate);
    }
   }
   throw new IOException("无法为收到的文件找到不冲突的名称。");
  }

  static string NextName(string path) {
   string directory = Path.GetDirectoryName(path) ?? "";
   string stem = Path.GetFileNameWithoutExtension(path);
   string suffix = Path.GetExtension(path);
   // "photo (3).jpg" continues at (4) instead of nesting another counter.
   int marker = stem.LastIndexOf(" (", StringComparison.Ordinal);
   if (marker > 0 && stem.EndsWith(")", StringComparison.Ordinal)) {
    string inner = stem.Substring(marker + 2, stem.Length - marker - 3);
    if (int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out int existing))
     return Path.Combine(directory, stem.Substring(0, marker) + " (" + (existing + 1).ToString(CultureInfo.InvariantCulture) + ")" + suffix);
   }
   return Path.Combine(directory, stem + " (1)" + suffix);
  }

  // Expire on the existing announcement loop. No additional timer or UI polling.
  internal void PrunePeers(long now) {
   bool changed = false;
   lock (gate) {
    foreach (var key in seenAt.Where(pair => now - pair.Value > PeerLifetimeMs).Select(pair => pair.Key).ToArray()) {
     seenAt.Remove(key);
     changed |= peers.Remove(key);
    }
   }
   if (changed) PeersChanged?.Invoke();
  }

  internal void Register(LocalSendDevice device) {
   if (device == null || string.IsNullOrEmpty(device.Fingerprint)) return;
   if (device.Fingerprint == identity.Fingerprint) return;
   bool changed;
   lock (gate) {
    if (!running) return;
    changed = !peers.TryGetValue(device.Fingerprint, out var previous) ||
      previous.Host != device.Host || previous.Port != device.Port ||
      previous.Alias != device.Alias;
    // A reinstall can replace a certificate on the same endpoint. Only remove
    // the obsolete discovery row. An existing send keeps its pinned fingerprint.
    if (changed && !string.IsNullOrWhiteSpace(device.Host) && device.Port > 0) {
     foreach (var old in peers.Where(pair => pair.Key != device.Fingerprint &&
             pair.Value.Host == device.Host && pair.Value.Port == device.Port).Select(pair => pair.Key).ToArray()) {
      peers.Remove(old);
      seenAt.Remove(old);
     }
    }
    peers[device.Fingerprint] = device;
    seenAt[device.Fingerprint] = Environment.TickCount64;
   }
   if (changed) PeersChanged?.Invoke();
  }

  LocalSendDevice CurrentAddress(LocalSendDevice peer) {
   if (string.IsNullOrEmpty(peer.Fingerprint)) return peer;
   lock (gate) return peers.TryGetValue(peer.Fingerprint, out var current) ? current : peer;
  }

  internal void RefreshDiscovery() {
   lock (discoveryGate) {
    if (!running || LoopbackOnly || !browsing) return;
    refreshRequested = announceRequested = true;
    Monitor.PulseAll(discoveryGate);
   }
  }
  void StartScan() {
   new Thread(ScanLoop) { IsBackground = true, Name = "localsend-scan" }.Start();
  }

  void ScanLoop() {
   while (running) {
    lock (discoveryGate) {
     while (running && !browsing) Monitor.Wait(discoveryGate);
     if (!running) return;
     if (!refreshRequested) Monitor.Wait(discoveryGate, 20000);
     if (!running) return;
     if (!browsing) continue;
     refreshRequested = false;
    }
    try { ScanOnce(); } catch (Exception) { }
   }
  }

  void ScanOnce() {
   var hosts = new HashSet<string>(StringComparer.Ordinal);
   foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
    foreach (var address in nic.GetIPProperties().UnicastAddresses) {
     if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
     byte[] ip = address.Address.GetAddressBytes();
     ip[3] = 0;
     string prefix = $"{ip[0]}.{ip[1]}.{ip[2]}.";
     for (int last = 1; last < 255; last++) hosts.Add(prefix + last);
    }
   }
   if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
    Console.WriteLine($"scan {hosts.Count} hosts");
   foreach (string host in hosts) {
    if (!running || !browsing) return;
    try {
     var device = Probe(host);
     if (device != null) {
      if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
       Console.WriteLine($"info {host} -> {device.Alias}");
      Register(device);
     }
    } catch (Exception) { }
   }
  }

  LocalSendDevice Probe(string host) {
   using (var plain = new System.Net.Sockets.TcpClient())
   using (Lifetime.Register(plain.Dispose)) {
    if (!running) return null;
    if (!plain.ConnectAsync(host, LocalSendDevice.DefaultPort).Wait(150)) return null;
    using (var ssl = new System.Net.Security.SslStream(plain.GetStream(), false, (sender, certificate, chain, errors) => true)) {
     ssl.ReadTimeout = 1500;
     ssl.WriteTimeout = 1500;
     ssl.AuthenticateAsClient(host);
     byte[] request = Encoding.ASCII.GetBytes($"GET {LocalSendDevice.ApiPrefix}/info HTTP/1.1\r\nHost: {host}:{LocalSendDevice.DefaultPort}\r\nConnection: close\r\n\r\n");
     ssl.Write(request, 0, request.Length);
     string head = ReadHead(ssl);
     if (head == null) return null;
     var parsed = ParseHead(head);
     if (parsed == null) return null;
     string body = ReadBody(ssl, parsed.Value.ContentLength);
     var device = LocalSendDevice.FromJson(body, host);
     if (device == null) return null;
     try {
      var cert = new X509Certificate2(ssl.RemoteCertificate);
      device.Fingerprint = LocalSendIdentity.FingerprintOf(cert.GetRawCertData());
     } catch (Exception) { }
     return device;
    }
   }
  }

  void StartDiscovery() {
   discovery = new UdpClient();
   discovery.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
   discovery.ExclusiveAddressUse = false;
   discovery.Client.Bind(new IPEndPoint(IPAddress.Any, LocalSendDevice.DefaultPort));
   discovery.EnableBroadcast = true;
   new Thread(ReceiveLoop) { IsBackground = true, Name = "localsend-discovery" }.Start();
   announceThread = new Thread(AnnounceLoop) { IsBackground = true, Name = "localsend-announce" };
   announceThread.Start();
  }

  void AnnounceLoop() {
   var group = new IPEndPoint(IPAddress.Parse(LocalSendDevice.MulticastAddress), LocalSendDevice.DefaultPort);
   var limited = new IPEndPoint(IPAddress.Broadcast, LocalSendDevice.DefaultPort);
   var joined = new HashSet<int>();
   while (running) {
    try {
     PrunePeers(Environment.TickCount64);
     byte[] payload = Encoding.UTF8.GetBytes(Self().ToJson());
     // Hotspot bridges often drop multicast, so also broadcast on every IPv4 subnet we are part of.
     var targets = new HashSet<IPEndPoint> { group, limited };
     var active = new HashSet<int>();
     foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
      if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
      IPInterfaceProperties properties;
      try { properties = nic.GetIPProperties(); }
      catch (NetworkInformationException) { continue; }
      // Reuse the announcement pass to follow Wi-Fi and hotspot changes without a polling timer.
      try {
       var ipv4 = properties.GetIPv4Properties();
       if (ipv4 != null && active.Add(ipv4.Index) && !joined.Contains(ipv4.Index)) {
        discovery.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
          new MulticastOption(group.Address, ipv4.Index));
        joined.Add(ipv4.Index);
       }
      } catch (Exception) { }
      foreach (var address in properties.UnicastAddresses) {
       if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
       var mask = address.IPv4Mask;
       if (mask == null) continue;
       byte[] ip = address.Address.GetAddressBytes(), m = mask.GetAddressBytes();
       byte[] b = new byte[4];
       for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | (byte)~m[i]);
       targets.Add(new IPEndPoint(new IPAddress(b), LocalSendDevice.DefaultPort));
      }
     }
     foreach (int index in joined.Except(active).ToArray()) {
      try {
       discovery.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DropMembership,
         new MulticastOption(group.Address, index));
      } catch (Exception) { }
      joined.Remove(index);
     }
     foreach (var endPoint in targets) {
      try {
       if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
        Console.WriteLine($"tx {endPoint} {payload.Length}B");
       discovery?.Send(payload, payload.Length, endPoint);
      } catch (Exception) { }
     }
    } catch (Exception) { }
    lock (discoveryGate) {
     if (!running) return;
     if (!announceRequested) Monitor.Wait(discoveryGate, browsing ? 5000 : 15000);
     announceRequested = false;
    }
   }
  }

  void ReceiveLoop() {
   var client = discovery;
   while (running && client != null) {
    try {
     var remote = new IPEndPoint(IPAddress.Any, 0);
     byte[] data = client.Receive(ref remote);
     if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
      Console.WriteLine($"rx {remote.Address}:{remote.Port} {data.Length}B");
     var device = LocalSendDevice.FromJson(Encoding.UTF8.GetString(data), remote.Address.ToString());
     if (device != null) Register(device);
    } catch (Exception) {
     if (!running) break;
     Thread.Sleep(250);
    }
   }
  }

  // ---- outbound ----

  public sealed class SendResult {
   public int Sent;
   public List<string> Failed = new List<string>();
   public List<string> FailureDetails = new List<string>();
   public bool Cancelled;
   /// <summary>Per-file outbound outcomes; the retry list works from these.</summary>
   internal readonly List<TransferResult> Files = new List<TransferResult>();

   internal void AddFailure(IEnumerable<string> paths, string detail) {
    Failed.AddRange(paths);
    FailureDetails.Add(detail);
   }
  }

  public SendResult SendFiles(LocalSendDevice peer, IReadOnlyList<string> files, Action<string, double> progress, Func<bool> cancelled, Action awaitingApproval = null) {
   var result = new SendResult();
   peer = CurrentAddress(peer);
   // Hash once per file: the value is announced in prepare-upload and kept on the result row.
   var declaredHashes = new string[files.Count];
   var sizes = new long[files.Count];
   string approvedSession = null;
   void CancelFrom(int index) {
    if (running && !string.IsNullOrEmpty(approvedSession)) {
     try {
      using var cancelConnection = OpenConnection(peer);
      string query = "?sessionId=" + Uri.EscapeDataString(approvedSession);
      cancelConnection.Stream.Write(Encoding.ASCII.GetBytes("POST " + LocalSendDevice.ApiPrefix +
        "/cancel" + query + " HTTP/1.1\r\nHost: localhost\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
      cancelConnection.Stream.Flush();
     } catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException ||
         ex is System.Security.Authentication.AuthenticationException || ex is ObjectDisposedException) {
      // A stopped peer must not turn a user cancellation into a failed retry.
     }
    }
    result.Cancelled = true;
    for (int rest = index; rest < files.Count; rest++)
     result.Files.Add(OutboundResult(peer, files[rest], declaredHashes[rest], FileOutcomeStatus.Cancelled,
       running ? "发送端取消。" : "已关闭多端互联。"));
   }
   for (int i = 0; i < files.Count; i++) {
    if (cancelled?.Invoke() == true) { CancelFrom(0); return result; }
    Lifetime.ThrowIfCancellationRequested();
    sizes[i] = new FileInfo(files[i]).Length;
    try {
     declaredHashes[i] = FileDigest.TryHashFile(files[i], Lifetime, cancelled);
    } catch (OperationCanceledException) {
     CancelFrom(0);
     return result;
    }
   }
   if (cancelled?.Invoke() == true) { CancelFrom(0); return result; }
   using var preparedConnection = OpenConnection(peer);
   var ssl = preparedConnection.Stream;
   // register + prepare-upload
   var entries = new StringBuilder();
   bool first = true;
   var ids = new List<string>();
   for (int i = 0; i < files.Count; i++) {
    string file = files[i];
    var info = new FileInfo(file);
    string id = Guid.NewGuid().ToString();
    ids.Add(id);
    if (!first) entries.Append(',');
    first = false;
    entries.Append(LsJson.Escape(id)).Append(":{")
     .Append("\"id\":").Append(LsJson.Escape(id)).Append(',')
     .Append("\"fileName\":").Append(LsJson.Escape(info.Name)).Append(',')
     .Append("\"size\":").Append(sizes[i].ToString(CultureInfo.InvariantCulture)).Append(',')
     .Append("\"fileType\":").Append(LsJson.Escape("application/octet-stream"));
    // LocalSend 2.1 FileDto.sha256 is an optional field: receivers that understand it verify the
    // payload, receivers that do not simply ignore it (the Android FileEntry already parses it).
    if (sizes[i] >= 1048576 && ResumeKey(peer.Fingerprint, declaredHashes[i]) is { Length: 64 } resumeKey)
     entries.Append(",\"seeseaKey\":").Append(LsJson.Escape(resumeKey));
    if (!string.IsNullOrEmpty(declaredHashes[i])) entries.Append(",\"sha256\":").Append(LsJson.Escape(declaredHashes[i]));
    entries.Append('}');
   }
   string body = "{\"info\":" + Self().ToJson() + ",\"files\":{" + entries + "}}";
   awaitingApproval?.Invoke();
   var prepared = PrepareUploadRemote(ssl, body, null, out string prepareFailure);
   preparedConnection.Dispose();
   Lifetime.ThrowIfCancellationRequested();
   if (prepared == null) {
    result.AddFailure(files, prepareFailure);
    for (int i = 0; i < files.Count; i++)
     result.Files.Add(OutboundResult(peer, files[i], declaredHashes[i], FileOutcomeStatus.Failed, prepareFailure));
    return result;
   }
   if (prepared.Resume) approvedSession = prepared.sessionId;
   for (int i = 0; i < files.Count; i++) {
    if (!running || (cancelled != null && cancelled())) {
     CancelFrom(i);
     break;
    }
    string id = ids[i];
    string name = Path.GetFileName(files[i]);
    if (!prepared.tokens.TryGetValue(id, out string token)) {
     result.AddFailure(new[] { files[i] }, name + "：手机未返回上传凭据。");
     result.Files.Add(OutboundResult(peer, files[i], declaredHashes[i], FileOutcomeStatus.Failed, "手机未返回该文件的上传凭据。"));
     continue;
    }
    long fileStarted = Environment.TickCount64;
    progress?.Invoke(name, 0);
    try {
     bool resumable = prepared.Resume && sizes[i] >= 1024 * 1024 && !string.IsNullOrEmpty(declaredHashes[i]);
     int? Send(long offset) {
      using var uploadConnection = OpenConnection(peer);
      if (sizes[i] - offset >= 1048576) {
       try {
        if (uploadConnection.Client.SendBufferSize < 1048576) uploadConnection.Client.SendBufferSize = 1048576;
       } catch (SocketException) { /* Keep the OS default on constrained hosts. */ }
      }
      return UploadRemote(uploadConnection.Stream, prepared.sessionId, id, token, files[i], sizes[i], cancelled,
       (sent, total) => progress?.Invoke(name, total == 0 ? 1 : (double)sent / total), resumable, offset);
     }
     int? status;
     long initial = 0;
     if (resumable && prepared.Checks.TryGetValue(id, out var check) && check.Offset > 0 &&
         check.Offset < sizes[i] && check.Prefix.Length == 64 &&
         Prefix(files[i], check.Offset, cancelled) == check.Prefix) initial = check.Offset;
     try { status = Send(initial); }
     catch (Exception ex) when (resumable && (ex is IOException || ex is SocketException)) { status = null; }
     if (resumable && (status == null || status == 500)) {
      foreach (int delay in new[] { 350, 1100, 2600 }) {
       Thread.Sleep(delay);
       if (!running || cancelled?.Invoke() == true) throw new OperationCanceledException();
       long offset;
       try {
        using var probe = OpenConnection(peer);
        string query = "?sessionId=" + Uri.EscapeDataString(prepared.sessionId) + "&fileId=" + Uri.EscapeDataString(id) + "&token=" + Uri.EscapeDataString(token);
        var bytes = Encoding.ASCII.GetBytes("POST " + LocalSendDevice.ApiPrefix + "/resume" + query + " HTTP/1.1\r\nHost: localhost\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        probe.Stream.Write(bytes, 0, bytes.Length);
        var response = ReadResponse(probe.Stream, 32);
        if (response?.Code != 200 || !long.TryParse(response.Body, out offset) || offset <= initial || offset >= sizes[i]) continue;
       } catch (Exception ex) when (ex is IOException || ex is SocketException) { continue; }
       initial = offset;
       try { status = Send(offset); }
       catch (Exception ex) when (ex is IOException || ex is SocketException) { status = null; }
       if (status != null && status != 500) break;
      }
     }
     long elapsed = Environment.TickCount64 - fileStarted;
     if (status == 200) {
      result.Sent++;
      result.Files.Add(OutboundResult(peer, files[i], declaredHashes[i], FileOutcomeStatus.Success, "", elapsed));
     } else {
      string failure = name + "：" + ResponseFailure("上传文件", status);
      result.AddFailure(new[] { files[i] }, failure);
      result.Files.Add(OutboundResult(peer, files[i], declaredHashes[i], FileOutcomeStatus.Failed, ResponseFailure("上传文件", status), elapsed));
     }
    } catch (Exception error) when (!running || error is OperationCanceledException) {
     CancelFrom(i);
     break;
    } catch (Exception error) when (error is IOException || error is SocketException || error is System.Security.Authentication.AuthenticationException) {
     result.AddFailure(new[] { files[i] }, name + "：上传中断。" + error.Message);
     result.Files.Add(OutboundResult(peer, files[i], declaredHashes[i], FileOutcomeStatus.Failed, "上传中断。" + error.Message, Environment.TickCount64 - fileStarted));
    }
   }
   return result;
  }

  internal static TransferResult OutboundResult(LocalSendDevice peer, string path, string localHash, FileOutcomeStatus status, string reason, long durationMs = 0) {
   FileInfo info = null;
   try { info = new FileInfo(path); } catch (Exception) { }
   string name = info != null ? info.Name : Path.GetFileName(path);
   long bytes = 0;
   try { if (info != null && info.Exists) bytes = info.Length; } catch (Exception) { }
   return new TransferResult {
    Direction = TransferDirection.Outbound,
    Status = TransferJournal.Map(status),
    FileName = string.IsNullOrEmpty(name) ? "file" : name,
    Path = path ?? "",
    Bytes = bytes,
    DurationMs = durationMs,
    Reason = reason ?? "",
    LocalSha256 = localHash ?? "",
    PeerAlias = peer == null ? "" : (peer.Alias ?? ""),
    Peer = peer,
    RetryPath = path ?? "",
    HashNote = string.IsNullOrEmpty(localHash) ? "本机哈希不可用。" : "已向接收端声明本机 SHA-256。"
   };
  }

  const int MaxInlineMessageBytes = 16 * 1024;

  public bool SendText(LocalSendDevice peer, string text, Action<string, double> progress = null) {
   if (peer == null || string.IsNullOrEmpty(text)) return false;
   peer = CurrentAddress(peer);
   if (PeerPlatform.ClipboardDelivery(peer) == PeerPlatform.Delivery.TextFile)
    return SendTextAsFile(peer, text, progress);
   if (Encoding.UTF8.GetByteCount(text) > MaxClipboardBytes || text.Contains('\0')) return false;
   using var connection = OpenConnection(peer);
   var ssl = connection.Stream;
   byte[] payload = Encoding.UTF8.GetBytes("{\"info\":" + Self().ToJson() + ",\"text\":" + LsJson.Escape(text) + "}");
   string header = "POST " + LocalSendDevice.ApiPrefix + "/text HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
    payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
   ssl.Write(Encoding.ASCII.GetBytes(header));
   ssl.Write(payload);
   ssl.Flush();
   bool ok = ReadResponse(ssl, 2 * 1024 * 1024)?.Code is 200 or 204;
   if (ok) progress?.Invoke("文字", 1);
   return ok;
  }

  internal const int MaxClipboardBytes = 256 * 1024;

  bool SendTextAsFile(LocalSendDevice peer, string text, Action<string, double> progress) {
   string path = Path.Combine(Path.GetTempPath(), "penguin-clipboard-" + Guid.NewGuid().ToString("N") + ".txt");
   try {
    File.WriteAllText(path, text, new UTF8Encoding(false));
    var result = SendFiles(peer, new[] { path }, progress, null);
    return result != null && result.Sent > 0;
   } catch (Exception) {
    return false;
   } finally {
    try { File.Delete(path); } catch (Exception) { }
   }
  }

  sealed class Connection : IDisposable {
   public CancellationTokenRegistration Registration;
   public TcpClient Client;
   public SslStream Stream;
   public void Dispose() {
    try { Stream?.Dispose(); } catch (Exception) { }
    try { Client?.Dispose(); } catch (Exception) { }
    Registration.Dispose();
   }
  }

  Connection OpenConnection(LocalSendDevice peer) {
   Lifetime.ThrowIfCancellationRequested();
   var client = new TcpClient();
   var registration = Lifetime.Register(client.Dispose);
   SslStream ssl = null;
   try {
    using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    client.ConnectAsync(peer.Host, peer.Port, connectTimeout.Token).GetAwaiter().GetResult();
    client.ReceiveTimeout = 40000;
    client.SendTimeout = 30000;
    ssl = new SslStream(client.GetStream(), false, (sender, certificate, chain, errors) => {
     if (certificate == null) return false;
     string hex = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
     string expected = peer.Fingerprint?.Replace(":", "").Replace("-", "").Trim();
     return string.Equals(hex, expected, StringComparison.OrdinalIgnoreCase);
    });
    if (PeerPlatform.IsIPhone(peer)) {
     ssl.AuthenticateAsClient("penguin-localsend", new X509CertificateCollection { clientIdentity.Value.Certificate },
       System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, false);
    } else {
     ssl.AuthenticateAsClient("penguin-localsend");
    }
    return new Connection { Client = client, Stream = ssl, Registration = registration };
   } catch (OperationCanceledException error) {
    registration.Dispose();
    ssl?.Dispose();
    client.Dispose();
    throw new IOException("连接手机超时。请确认对方已开启附近互传，然后刷新设备。", error);
   } catch {
    registration.Dispose();
    ssl?.Dispose();
    client.Dispose();
    throw;
   }
  }

  internal sealed class Prepared {
   internal Dictionary<string, (long Offset, string Prefix)> Checks = new(StringComparer.Ordinal);
   public bool Resume; public string sessionId; public Dictionary<string, string> tokens; }

  Prepared PrepareUploadRemote(SslStream ssl, string json, string pin, out string failure) {
   byte[] payload = Encoding.UTF8.GetBytes(json);
   string query = "";
   if (!string.IsNullOrEmpty(pin)) query += "?pin=" + Uri.EscapeDataString(pin);
   string head = "POST " + LocalSendDevice.ApiPrefix + "/prepare-upload" + query + " HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: " +
     payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
   byte[] headBytes = Encoding.ASCII.GetBytes(head);
   ssl.Write(headBytes, 0, headBytes.Length);
   ssl.Write(payload, 0, payload.Length);
   ssl.Flush();
   var response = ReadResponse(ssl);
   failure = ResponseFailure("准备传输", response?.Code);
   if (response == null || response.Code != 200) return null;
   var prepared = ParsePreparedUpload(response.Body);
   failure = "准备传输失败。手机返回的上传信息不完整。";
   return prepared;
  }

  static string ResponseFailure(string stage, int? status) {
   string reason = status switch {
    null => "未收到手机响应。",
    403 => "对方拒绝了请求或未及时确认（HTTP 403）。",
    408 => "对方未及时确认，请重新发送。",
    409 => "对方正在确认另一条请求，请稍后发送。",
    413 => "文件超过手机允许的接收大小（HTTP 413）。",
    _ => $"手机返回 HTTP {status}。",
   };
   return stage + "失败。" + reason;
  }

  /// <summary>
  /// Parses a `prepare-upload` response body. The phone (LocalSendServer.prepareUpload) answers
  /// `{"sessionId":"...","files":{"<fileId>":"<token>"}}` where each value IS the token string,
  /// which is what the LocalSend spec says. Some early builds wrapped it as `{"token":"..."}`,
  /// so both shapes are accepted — accepting only one leaves the token table empty and makes
  /// every file look like it failed, with no reason shown to the user.
  /// </summary>
  internal static Prepared ParsePreparedUpload(string body) {
   var map = LsJson.ParseObject(body);
   if (map == null) return null;
   string sessionId = LsJson.Str(map, "sessionId");
   if (string.IsNullOrEmpty(sessionId)) return null;
   var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
   if (map.TryGetValue("files", out object files) && files is Dictionary<string, object> fileMap) {
    foreach (var pair in fileMap) {
     string token = null;
     if (pair.Value is Dictionary<string, object> entry) token = LsJson.Str(entry, "token");
     else if (pair.Value is string text) token = text;
     if (!string.IsNullOrEmpty(token)) tokens[pair.Key] = token;
    }
   }
   var result = new Prepared { Resume = map.TryGetValue("seeseaResume", out var flag) && flag is true, sessionId = sessionId, tokens = tokens };
   if (result.Resume && map.TryGetValue("seeseaCheckpoints", out var data) && data is Dictionary<string, object> checks) {
    foreach (var pair in checks) {
     if (tokens.ContainsKey(pair.Key) && pair.Value is Dictionary<string, object> checkpoint) {
      result.Checks[pair.Key] = (LsJson.Long(checkpoint, "offset", 0), FileDigest.Normalize(LsJson.Str(checkpoint, "prefix")));
     }
    }
   }
   return result;
  }

  int? UploadRemote(SslStream ssl, string sessionId, string fileId, string token, string path,
                    long size, Func<bool> cancelled, Action<long, long> progress, bool resumable, long offset) {
   using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
   if (input.Length != size) throw new IOException("确认后源文件大小发生变化，请重新选择文件。");
   string query = "?sessionId=" + Uri.EscapeDataString(sessionId) + "&fileId=" + Uri.EscapeDataString(fileId) + "&token=" + Uri.EscapeDataString(token);
   input.Position = offset;
   if (resumable) query += "&offset=" + offset.ToString(CultureInfo.InvariantCulture);
   string head = "POST " + LocalSendDevice.ApiPrefix + "/upload" + query + " HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/octet-stream\r\nContent-Length: " +
     (size - offset).ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
   byte[] headBytes = Encoding.ASCII.GetBytes(head);
   ssl.Write(headBytes, 0, headBytes.Length);
   var pool = System.Buffers.ArrayPool<byte>.Shared;
   byte[] buffer = pool.Rent(size - offset >= 1048576 ? 262144 : 65536);
   try {
    long sent = offset;
    long lastUpdate = Environment.TickCount64;
    while (sent < size) {
     if (!running || cancelled?.Invoke() == true) throw new OperationCanceledException();
     int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, size - sent));
     if (read <= 0) throw new EndOfStreamException("源文件提前结束。");
     ssl.Write(buffer, 0, read);
     sent += read;
     long now = Environment.TickCount64;
     if (sent == offset + read || sent == size || now - lastUpdate >= 250) {
      lastUpdate = now;
      progress?.Invoke(sent, size);
     }
    }
   } finally {
    pool.Return(buffer, clearArray: true);
   }
   ssl.Flush();
   var response = ReadResponse(ssl);
   return response?.Code;
  }

  struct Request {
   public string Method;
   public string Path;
   public Dictionary<string, string> Query;
   public Dictionary<string, string> Headers;
   public long ContentLength;
   public string RemoteHost;
  }

  static Request? ParseHead(string head) {
   var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
   if (lines.Length == 0) return null;
   var parts = lines[0].Split(' ');
   if (parts.Length < 2) return null;
   string method = parts[0];
   string target = parts[1];
   string path = target;
   var query = new Dictionary<string, string>(StringComparer.Ordinal);
   int question = target.IndexOf('?');
   if (question >= 0) {
    path = target.Substring(0, question);
    foreach (string pair in target.Substring(question + 1).Split('&')) {
     if (pair.Length == 0) continue;
     int equals = pair.IndexOf('=');
     string key = equals < 0 ? pair : pair.Substring(0, equals);
     string value = equals < 0 ? "" : pair.Substring(equals + 1);
     query[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value);
    }
   }
   var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
   for (int i = 1; i < lines.Length; i++) {
    int colon = lines[i].IndexOf(':');
    if (colon <= 0) continue;
    headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
   }
   long length = 0;
   headers.TryGetValue("Content-Length", out string raw);
   if (raw != null) long.TryParse(raw, out length);
   return new Request { Method = method, Path = path, Query = query, Headers = headers, ContentLength = length };
  }

  static string ReadHead(Stream stream) {
   var builder = new StringBuilder();
   while (true) {
    int value = stream.ReadByte();
    if (value < 0) return builder.Length > 0 ? builder.ToString() : null;
    builder.Append((char)value);
    if (builder.Length >= 4 && builder.ToString(builder.Length - 4, 4) == "\r\n\r\n") return builder.ToString();
    if (builder.Length > 64 * 1024) return null;
   }
  }

  static string ReadBody(Stream stream, long length) {
   if (length <= 0) return "";
   byte[] buffer = new byte[length];
   int offset = 0;
   while (offset < buffer.Length) {
    if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
     Console.WriteLine($"body want={length} got={offset}");
    int read = stream.Read(buffer, offset, buffer.Length - offset);
    if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
     Console.WriteLine($"body read={read}");
    if (read <= 0) break;
    offset += read;
   }
   return Encoding.UTF8.GetString(buffer, 0, offset);
  }

  static void Respond(Stream stream, int code, string body) {
   if (Environment.GetEnvironmentVariable("PENGUIN_LS_TRACE") == "1")
    Console.WriteLine($"respond {code} {body?.Length ?? 0}B");
   byte[] payload = Encoding.UTF8.GetBytes(body ?? "");
   string head = "HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + Reason(code) + "\r\n" +
     "Content-Type: application/json\r\n" +
     "Content-Length: " + payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\n" +
     "Connection: close\r\n\r\n";
   byte[] headBytes = Encoding.ASCII.GetBytes(head);
   stream.Write(headBytes, 0, headBytes.Length);
   if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
   stream.Flush();
  }

  static string Reason(int code) {
   switch (code) {
    case 200: return "OK";
    case 204: return "No Content";
    case 400: return "Bad Request";
    case 403: return "Forbidden";
    case 408: return "Request Timeout";
    case 409: return "Conflict";
    case 404: return "Not Found";
    case 413: return "Payload Too Large";
    case 503: return "Service Unavailable";
    default: return "Error";
   }
  }

  sealed class Response { public int Code; public string Body; }

  static Response ReadResponse(SslStream ssl, long maximumLength = long.MaxValue) {
   string head = ReadHead(ssl);
   if (head == null) return null;
   var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
   var parts = lines[0].Split(' ');
   if (parts.Length < 2 || !int.TryParse(parts[1], out int code)) return null;
   long length = 0;
   for (int i = 1; i < lines.Length; i++) {
    int colon = lines[i].IndexOf(':');
    if (colon > 0 && lines[i].Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) {
     long.TryParse(lines[i].Substring(colon + 1).Trim(), out length);
    }
   }
   if (length > maximumLength) return null;
   string body = ReadBody(ssl, length);
   return new Response { Code = code, Body = body };
  }

  public void Dispose() {
   Stop();
   identity?.Dispose();
   if (clientIdentity.IsValueCreated) clientIdentity.Value.Dispose();
   identity = null;
  }
 }
}
