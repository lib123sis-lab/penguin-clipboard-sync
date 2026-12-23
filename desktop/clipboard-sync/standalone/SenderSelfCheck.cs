// SPDX-License-Identifier: LGPL-2.1-or-later
// M-66B: drive the real Windows sender against a controllable LocalSend TLS peer so per-file
// success/failure/cancel rows, retry-only-failed and the per-file SHA-256 can be verified without
// a phone. The mock peer speaks the same prepare-upload/upload wire format as the Android side.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace Penguin.ClipboardSync {
 internal static class SenderSelfCheck {
  static void CheckRestart(string temp, Action<string, bool, string> check) {
   string inbox = temp + "/restart-inbox"; // Also exercise mixed Windows path separators.
   string source = Path.Combine(temp, "restart.bin");
   byte[] data = new byte[3000000];
   RandomNumberGenerator.Fill(data);
   File.WriteAllBytes(source, data);
   string hash = FileDigest.TryHashFile(source);
   int approvals = 0;
   LocalSendService Sender() => new LocalSendService(Path.Combine(temp, "restart-left"),
       "Sender", Path.Combine(temp, "restart-out"), 0) { LoopbackOnly = true };
   LocalSendService Receiver() => new LocalSendService(Path.Combine(temp, "restart-right"),
       "Receiver", inbox, 0) { LoopbackOnly = true, ConfirmReceive = _ => { approvals++; return true; } };
   string stage;
   const int offset = 1700000;
   using (var left = Sender())
   using (var right = Receiver()) {
    string key = left.ResumeKey(right.Fingerprint, hash);
    stage = right.CheckpointPath(left.Fingerprint, key, hash, data.Length, Path.GetFileName(source));
    File.WriteAllBytes(stage, data.AsSpan(0, offset).ToArray());
    check("different sender cannot inherit staged bytes", stage != right.CheckpointPath(right.Fingerprint,
       key, hash, data.Length, Path.GetFileName(source)), "");
   }
   using (var left = Sender())
   using (var right = Receiver()) {
    left.Start();
    right.Start();
    var peer = new LocalSendDevice { Host = "127.0.0.1", Port = right.Port, Fingerprint = right.Fingerprint, Alias = "Receiver" };
    for (int pass = 0; pass < 2; pass++) {
     if (pass == 1) File.WriteAllBytes(stage, new byte[offset]);
     double first = 0;
     var result = left.SendFiles(peer, new[] { source }, (_, progress) => {
      if (first == 0 && progress > 0) first = progress;
     }, null);
     bool good = result.Sent == 1 && !File.Exists(stage) && approvals == pass + 1;
     string[] files = Directory.GetFiles(inbox, "*.bin", SearchOption.AllDirectories);
     good &= files.Length == pass + 1 && Array.TrueForAll(files, path => FileDigest.TryHashFile(path) == hash);
     check(pass == 0 ? "restart uses existing prefix after new approval" : "damaged prefix restarts at byte zero",
       good && first > 0 && (pass == 0 ? first > .56 : first < .56), "first=" + first + " sent=" + result.Sent);
    }
   }
  }

  internal static void Run(string temp, Action<string, bool, string> check) {
   CheckRestart(temp, check);
   string files = Path.Combine(temp, "m66b-files");
   Directory.CreateDirectory(files);
   string okPath = Path.Combine(files, "m66b-ok.txt");
   string badPath = Path.Combine(files, "m66b-bad.bin");
   string cancelOne = Path.Combine(files, "m66b-cancel-one.txt");
   string cancelTwo = Path.Combine(files, "m66b-cancel-two.txt");
   File.WriteAllText(okPath, "M-66B ok payload");
   byte[] badBytes = new byte[2048];
   for (int i = 0; i < badBytes.Length; i++) badBytes[i] = (byte)(i * 31);
   File.WriteAllBytes(badPath, badBytes);
   File.WriteAllText(cancelOne, "M-66B cancel one");
   File.WriteAllText(cancelTwo, "M-66B cancel two");
   string okHash = FileDigest.HashFile(okPath);
   string badHash = FileDigest.HashFile(badPath);

   // The mock fails the second file once (HTTP 500); the retry after that must succeed. It also
   // records the exact bytes and the sha256 declared in prepare-upload for every upload.
   var mock = new MockPeer(temp, "m66b-bad.bin", 1);
   try {
    var peer = new LocalSendDevice {
     Alias = "M66B Mock",
     Model = "MockPeer",
     DeviceType = "desktop",
     Host = "127.0.0.1",
     Port = mock.Port,
     Fingerprint = mock.Fingerprint
    };
    LocalSendRuntime.Start(Path.Combine(temp, "m66b-state"), "M-66B selfcheck", 0);
    try {
     int approvalCount = 0;
     bool earlyProgress = false;
     var result = LocalSendRuntime.SendFiles(peer, new[] { okPath, badPath },
         (_, _) => { if (approvalCount != 1) earlyProgress = true; }, null,
         awaitingApproval: () => approvalCount++);
     check("batch reports approval before upload progress exactly once",
         approvalCount == 1 && !earlyProgress, "requests=" + approvalCount);
     check("M-66B sender reports one success and one per-file HTTP 500 failure",
         result != null && result.Sent == 1 && result.Failed.Count == 1 && result.Files.Count == 2 &&
         result.Files[0].Status == TransferStatus.Success && result.Files[1].Status == TransferStatus.Failed,
         result == null ? "null" : "sent=" + result.Sent + " failed=" + result.Failed.Count +
             " files=" + DescribeFiles(result.Files));

     var rows = LocalSendRuntime.Transfers(LocalSendRuntime.VisibleTransfers);
     var okRow = Row(rows, "m66b-ok.txt");
     var badRow = Row(rows, "m66b-bad.bin");
     check("M-66B journal keeps per-file status, hash and the peer said nothing extra",
         okRow != null && badRow != null &&
         okRow.Status == TransferStatus.Success && okRow.LocalSha256 == okHash &&
         badRow.Status == TransferStatus.Failed && badRow.LocalSha256 == badHash &&
         badRow.Reason.IndexOf("HTTP 500", StringComparison.Ordinal) >= 0 &&
         okRow.PeerAlias == "M66B Mock" && badRow.PeerAlias == "M66B Mock",
         (okRow == null ? "no ok row" : okRow.StatusText + " " + okRow.LocalSha256) + " / " +
         (badRow == null ? "no bad row" : badRow.StatusText + " " + badRow.Reason));
     check("M-66B only the failed file is retryable; success never is",
         okRow != null && badRow != null && !okRow.Retryable && badRow.Retryable &&
         LocalSendRuntime.RetryableOutboundCount() == 1,
         "okRetryable=" + (okRow != null && okRow.Retryable) + " badRetryable=" + (badRow != null && badRow.Retryable) +
         " count=" + LocalSendRuntime.RetryableOutboundCount());

     var okUpload = mock.FindUpload("m66b-ok.txt");
     var badUpload = mock.FindUpload("m66b-bad.bin");
     check("M-66B mock peer received exact bytes and the declared SHA-256",
         okUpload != null && badUpload != null &&
         okUpload.Bytes == new FileInfo(okPath).Length && okUpload.Sha256 == okHash && okUpload.Status == 200 &&
         badUpload.Bytes == badBytes.Length && badUpload.Sha256 == badHash && badUpload.Status == 500,
         "ok=" + UploadText(okUpload) + " bad=" + UploadText(badUpload));
     check("M-66B per-file hash is the same lowercase 64-hex value Android declares",
         okHash.Length == 64 && badHash.Length == 64 &&
         FileDigest.Normalize(okHash) == okHash && FileDigest.Normalize(badHash) == badHash,
         okHash + " / " + badHash);

     var firstBatch = new List<TransferResult> { okRow, badRow };
     var summary = TransferJournal.Summarize(firstBatch);
     check("M-66B summary counts success/failure and bytes in the Android layout",
         summary.Total == 2 && summary.Success == 1 && summary.Failed == 1 && summary.Cancelled == 0 &&
         summary.Bytes == new FileInfo(okPath).Length + new FileInfo(badPath).Length &&
         summary.Describe() == "传输汇总：成功 1 · 失败 1 · 取消 0，共 2 个文件 / " +
             FileDigest.FormatBytes(new FileInfo(okPath).Length + new FileInfo(badPath).Length),
         summary.Describe());

     // The clipboard sender deletes its %TEMP% file in a finally block. A failed row must keep a
     // copy under the state directory, exactly like Android's files/localsend/retry/<id>.
     string retryRoot = Path.Combine(temp, "m66b-state", "retry");
     string retryCopy = badRow == null ? "" : badRow.RetryPath;
     bool retained = badRow != null && !string.IsNullOrEmpty(retryCopy) &&
         !string.Equals(retryCopy, badPath, StringComparison.OrdinalIgnoreCase) &&
         retryCopy.StartsWith(retryRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(retryCopy);
     check("M-66B failed temp file is copied into the retry directory", retained, retryCopy);
     File.Delete(badPath);
     check("M-66B retry copy survives deletion of the original temp file",
         !File.Exists(badPath) && File.Exists(retryCopy), "original=" + File.Exists(badPath) + " copy=" + File.Exists(retryCopy));

     string retry = LocalSendRuntime.RetryFailedTransfers(true);
     var afterRetry = LocalSendRuntime.Transfers(LocalSendRuntime.VisibleTransfers);
     var retriedRow = Row(afterRetry, "m66b-bad.bin");
     check("M-66B retries exactly the failed row and folds the result into the same journal line",
         retry.IndexOf("已重试 1 个失败项", StringComparison.Ordinal) >= 0 &&
         retriedRow != null && retriedRow.Id == badRow.Id && retriedRow.Status == TransferStatus.Success &&
         retriedRow.Attempt == 2 && !retriedRow.Retryable,
         retry + " / " + (retriedRow == null ? "no row" : retriedRow.StatusText + " attempt=" + retriedRow.Attempt));
     check("M-66B retry never resends the successful file",
         mock.CountUploads("m66b-ok.txt") == 1 && mock.CountUploads("m66b-bad.bin") == 2,
         "ok=" + mock.CountUploads("m66b-ok.txt") + " bad=" + mock.CountUploads("m66b-bad.bin"));
     check("M-66B a successful retry removes the retained copy",
         !File.Exists(retryCopy), retryCopy);
     var retriedSummary = TransferJournal.Summarize(new List<TransferResult> { okRow, retriedRow });
     check("M-66B summary after retry is success 2 / failure 0 / cancel 0",
         retriedSummary.Total == 2 && retriedSummary.Success == 2 && retriedSummary.Failed == 0 &&
         retriedSummary.Cancelled == 0 && retriedSummary.Retryable == 0,
         retriedSummary.Describe());

     var cancelResult = LocalSendRuntime.SendFiles(peer, new[] { cancelOne, cancelTwo }, null, () => true);
     bool allCancelled = cancelResult != null && cancelResult.Files.Count == 2;
     if (allCancelled) foreach (var file in cancelResult.Files) allCancelled &= file.Status == TransferStatus.Cancelled;
     check("M-66B a cancelled send marks every file cancelled and never uploads it",
         allCancelled && cancelResult.Cancelled && mock.CountUploads("m66b-cancel-one.txt") == 0 &&
         mock.CountUploads("m66b-cancel-two.txt") == 0,
         cancelResult == null ? "null" : "cancelled=" + cancelResult.Cancelled + " " + DescribeFiles(cancelResult.Files));
     var cancelRows = LocalSendRuntime.Transfers(LocalSendRuntime.VisibleTransfers);
     var oneRow = Row(cancelRows, "m66b-cancel-one.txt");
     var twoRow = Row(cancelRows, "m66b-cancel-two.txt");
     check("M-66B cancelled rows stay cancelled and cannot be retried",
         oneRow != null && twoRow != null && oneRow.Status == TransferStatus.Cancelled &&
         twoRow.Status == TransferStatus.Cancelled && !oneRow.Retryable && !twoRow.Retryable,
         (oneRow == null ? "no row" : oneRow.StatusText) + " / " + (twoRow == null ? "no row" : twoRow.StatusText));
     var cancelSummary = TransferJournal.Summarize(new List<TransferResult> { oneRow, twoRow });
     check("M-66B cancelled rows use the same summary buckets as Android",
         cancelSummary.Total == 2 && cancelSummary.Success == 0 && cancelSummary.Failed == 0 &&
         cancelSummary.Cancelled == 2 && cancelSummary.Retryable == 0,
         cancelSummary.Describe());

     int uploadsBeforeNoop = mock.UploadCount;
     string noop = LocalSendRuntime.RetryFailedTransfers(true);
     check("M-66B retry refuses when no failed rows remain and uploads nothing",
         noop.IndexOf("没有可重试", StringComparison.Ordinal) >= 0 && mock.UploadCount == uploadsBeforeNoop,
         noop + " uploads=" + uploadsBeforeNoop + "->" + mock.UploadCount);

     File.WriteAllBytes(cancelOne, new byte[512 * 1024]);
     bool stop = false;
     var interrupted = LocalSendRuntime.SendFiles(peer, new[] { cancelOne, cancelTwo },
       (_, progress) => { if (progress > 0 && progress < 1) stop = true; }, () => stop);
     check("cancelling mid-file interrupts the current stream and skips subsequent files",
       mock.UploadCount == uploadsBeforeNoop && interrupted.Cancelled && interrupted.Sent == 0 && interrupted.Files.Count == 2 &&
       interrupted.Files.TrueForAll(row => row.Status == TransferStatus.Cancelled),
       DescribeFiles(interrupted.Files));

     if (Environment.GetEnvironmentVariable("SEESEA_BENCH") == "1") {
      var block = new byte[1024 * 1024];
      RandomNumberGenerator.Fill(block);
      foreach (int mib in new[] { 1, 64, 128 }) {
       var video = Path.Combine(files, "transfer-bench-" + mib + ".mp4");
       using (var output = File.Create(video))
        for (int i = 0; i < mib; i++) output.Write(block);
       var expected = FileDigest.HashFile(video);
       for (int trial = 0; trial < 6; trial++) {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var batch = LocalSendRuntime.SendFiles(peer, new[] { video }, null, null);
        watch.Stop();
        check("TLS benchmark " + trial, batch.Sent == 1 && mock.LastUploadHash(Path.GetFileName(video)) == expected,
          watch.ElapsedMilliseconds + " ms / " + mib + " MiB");
       }
      }
     }
     int beforeText = mock.UploadCount;
     mock.RequireClientCertificate = true;
     peer.Model = "iPhone";
     peer.DeviceType = "mobile";
     check("iPhone text file upload works with mandatory TLS client authentication",
       LocalSendRuntime.SendText(peer, "hello") && mock.UploadCount == beforeText + 1,
       "uploads=" + mock.UploadCount);
    } finally {
     LocalSendRuntime.Stop();
    }
   } finally {
    mock.Dispose();
   }
  }

  static TransferResult Row(IEnumerable<TransferResult> rows, string name) {
   foreach (var row in rows) {
    if (row != null && row.Direction == TransferDirection.Outbound &&
        string.Equals(row.FileName, name, StringComparison.OrdinalIgnoreCase)) return row;
   }
   return null;
  }

  static string DescribeFiles(IEnumerable<TransferResult> rows) {
   var builder = new StringBuilder();
   foreach (var row in rows) {
    if (builder.Length > 0) builder.Append(", ");
    builder.Append(row.FileName).Append(':').Append(row.Status);
   }
   return builder.ToString();
  }

  static string UploadText(Upload upload) {
   if (upload == null) return "missing";
   return upload.Name + " " + upload.Bytes + "B " + upload.Status + " sha=" + FileDigest.Short(upload.Sha256);
  }

  internal sealed class Upload {
   internal string FileId = "";
   internal string Name = "";
   internal long Bytes;
   internal string Sha256 = "";
   internal int Status;
  }

  /// <summary>Tiny HTTPS LocalSend receiver with a one-shot HTTP 500 knob and upload accounting.</summary>
  sealed class MockPeer : IDisposable {
   readonly LocalSendIdentity identity;
   readonly TcpListener listener;
   readonly Thread accept;
   readonly object gate = new object();
   readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.Ordinal);
   readonly Dictionary<string, string> declaredHashes = new Dictionary<string, string>(StringComparer.Ordinal);
   readonly List<Upload> uploads = new List<Upload>();
   readonly string failName;
   int failRemaining;
   volatile bool running = true;

   internal int Port { get; }
   internal volatile bool RequireClientCertificate;
   internal string Fingerprint => identity.Fingerprint;

   internal MockPeer(string temp, string failFileName, int failTimes) {
    identity = LocalSendIdentity.LoadOrCreate(Path.Combine(temp, "m66b-mock-identity"));
    failName = failFileName ?? "";
    failRemaining = failTimes;
    listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    accept = new Thread(AcceptLoop) { IsBackground = true, Name = "m66b-mock-peer" };
    accept.Start();
   }

   internal int UploadCount { get { lock (gate) return uploads.Count; } }

   internal string LastUploadHash(string name) {
    lock (gate) return uploads.FindLast(u => u.Name == name)?.Sha256;
   }

   internal Upload FindUpload(string name) {
    lock (gate) {
     foreach (var upload in uploads) if (string.Equals(upload.Name, name, StringComparison.OrdinalIgnoreCase)) return upload;
    }
    return null;
   }

   internal int CountUploads(string name) {
    int count = 0;
    lock (gate) {
     foreach (var upload in uploads) if (string.Equals(upload.Name, name, StringComparison.OrdinalIgnoreCase)) count++;
    }
    return count;
   }

   void AcceptLoop() {
    while (running) {
     TcpClient client;
     try { client = listener.AcceptTcpClient(); } catch (Exception) { break; }
     ThreadPool.QueueUserWorkItem(_ => Handle(client));
    }
   }

   void Handle(TcpClient client) {
    using (client) {
     try {
      client.ReceiveTimeout = 10000;
      client.SendTimeout = 10000;
      bool requireClient = RequireClientCertificate;
      using var ssl = new SslStream(client.GetStream(), false, (_, cert, _, _) => !requireClient || cert != null);
      ssl.AuthenticateAsServer(identity.Certificate, requireClient,
          System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, false);
      var request = ReadRequest(ssl);
      if (request != null) Route(ssl, request);
     } catch (Exception) { }
    }
   }

   sealed class Request {
    internal string Method = "";
    internal string Path = "";
    internal Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.Ordinal);
    internal byte[] Body = Array.Empty<byte>();
   }

   static Request ReadRequest(SslStream ssl) {
    var head = new MemoryStream();
    int matched = 0;
    while (matched < 4) {
     int value = ssl.ReadByte();
     if (value < 0) return null;
     head.WriteByte((byte)value);
     if (value == '\r' || value == '\n') {
      matched = (matched, value) switch {
       (0, '\r') => 1,
       (1, '\n') => 2,
       (2, '\r') => 3,
       (3, '\n') => 4,
       (_, '\r') => 1,
       _ => 0
      };
     } else {
      matched = 0;
     }
     if (head.Length > 64 * 1024) throw new IOException("request head too large");
    }
    string[] lines = Encoding.UTF8.GetString(head.ToArray()).Split("\r\n");
    string[] first = lines[0].Split(' ');
    var request = new Request { Method = first[0] };
    string target = first.Length > 1 ? first[1] : "/";
    string path = target;
    int queryAt = target.IndexOf('?');
    if (queryAt >= 0) {
     path = target.Substring(0, queryAt);
     foreach (string pair in target.Substring(queryAt + 1).Split('&')) {
      int equals = pair.IndexOf('=');
      if (equals <= 0) continue;
      request.Query[Uri.UnescapeDataString(pair.Substring(0, equals))] = Uri.UnescapeDataString(pair.Substring(equals + 1));
     }
    }
    request.Path = path;
    long length = 0;
    foreach (string line in lines) {
     int colon = line.IndexOf(':');
     if (colon <= 0) continue;
     if (line.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
      long.TryParse(line.Substring(colon + 1).Trim(), out length);
    }
    if (length > (Environment.GetEnvironmentVariable("SEESEA_BENCH") == "1" ? 128L : 8L) * 1024 * 1024) throw new IOException("body too large");
    request.Body = new byte[length];
    int offset = 0;
    while (offset < request.Body.Length) {
     int read = ssl.Read(request.Body, offset, request.Body.Length - offset);
     if (read <= 0) break;
     offset += read;
    }
    if (offset != request.Body.Length) throw new IOException("short body");
    return request;
   }

   void Route(SslStream ssl, Request request) {
    if (request.Path.EndsWith("/prepare-upload", StringComparison.Ordinal)) {
     string body = Encoding.UTF8.GetString(request.Body);
     var map = LsJson.ParseObject(body);
     var ids = new List<string>();
     if (map != null && map.TryGetValue("files", out object filesObj) &&
         filesObj is Dictionary<string, object> files) {
      foreach (var pair in files) {
       string name = pair.Key;
       if (pair.Value is Dictionary<string, object> entry) {
        name = LsJson.Str(entry, "fileName") ?? pair.Key;
        string sha = FileDigest.Normalize(LsJson.Str(entry, "sha256"));
        lock (gate) {
         names[pair.Key] = name;
         declaredHashes[pair.Key] = sha;
        }
       }
       ids.Add(pair.Key);
      }
     }
     var builder = new StringBuilder("{\"sessionId\":\"m66b-session\",\"files\":{");
     for (int i = 0; i < ids.Count; i++) {
      if (i > 0) builder.Append(',');
      builder.Append(LsJson.Escape(ids[i])).Append(":\"token-").Append(ids[i]).Append('"');
     }
     builder.Append("}}");
     Respond(ssl, 200, builder.ToString());
     return;
    }
    if (request.Path.EndsWith("/upload", StringComparison.Ordinal)) {
     request.Query.TryGetValue("fileId", out string fileId);
     fileId ??= "";
     string name;
     string declared;
     lock (gate) {
      names.TryGetValue(fileId, out name);
      declaredHashes.TryGetValue(fileId, out declared);
     }
     name ??= fileId;
     declared ??= "";
     string actual = FileDigest.ToHex(SHA256.HashData(request.Body));
     bool fail;
     lock (gate) {
      fail = failRemaining > 0 && string.Equals(name, failName, StringComparison.OrdinalIgnoreCase);
      if (fail) failRemaining--;
      uploads.Add(new Upload {
       FileId = fileId, Name = name, Bytes = request.Body.Length, Sha256 = actual, Status = fail ? 500 : 200
      });
     }
     if (declared.Length > 0 && !string.Equals(declared, actual, StringComparison.OrdinalIgnoreCase)) {
      Respond(ssl, 500, "{\"error\":\"sha mismatch\"}");
      return;
     }
     Respond(ssl, fail ? 500 : 200, fail ? "{\"error\":\"mock failure\"}" : "{\"sessionId\":\"m66b-session\"}");
     return;
    }
    if (request.Path.EndsWith("/cancel", StringComparison.Ordinal)) {
     Respond(ssl, 200, "{}");
     return;
    }
    Respond(ssl, 200, "{}");
   }

   static void Respond(SslStream ssl, int code, string body) {
    byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
    string reason = code == 200 ? "OK" : (code == 500 ? "Internal Server Error" : "Error");
    string head = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: application/json\r\nContent-Length: " +
        bytes.Length + "\r\nConnection: close\r\n\r\n";
    byte[] headBytes = Encoding.ASCII.GetBytes(head);
    ssl.Write(headBytes, 0, headBytes.Length);
    ssl.Write(bytes, 0, bytes.Length);
    ssl.Flush();
   }

   public void Dispose() {
    running = false;
    try { listener.Stop(); } catch (Exception) { }
    try { identity.Dispose(); } catch (Exception) { }
   }
  }
 }
}
