// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Text;

namespace Penguin.ClipboardSync {
 // Headless checks for the parts that do not need a window: explorer argument fallbacks.
 // Invoked by `PenguinClipboardSync.exe --self-check[=path]`.
 internal static class SelfCheck {
  internal static int Run(string outputPath) {
   var lines = new List<string>();
   int failures = 0;
   void Check(string name, bool ok, string detail = "") {
    lines.Add((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : " :: " + detail));
    if (!ok) failures++;
   }

   using (var tickets = new StreamReader(typeof(SelfCheck).Assembly.GetManifestResourceStream("localsend-tickets.tsv"))) {
    int count = 0;
    while (tickets.ReadLine() is string row) {
     var parts = row.Split('\t');
     var response = LocalSendService.ParsePreparedUpload(parts[2]);
     Check("shared Android ticket " + parts[0], response != null && response.tokens.TryGetValue(parts[0], out var token) && token == parts[1]);
     count++;
    }
    Check("shared ticket coverage", count >= 2);
   }

   string temp = Path.Combine(Path.GetTempPath(), "penguin-selfcheck-" + Guid.NewGuid().ToString("N"));
   Directory.CreateDirectory(temp);
   try {
    string file = Path.Combine(temp, "sample file.txt");
    File.WriteAllText(file, "hello");
    Check("explorer selects an existing file", ExplorerTarget.BuildArguments(file, temp) == "/select,\"" + file + "\"", ExplorerTarget.BuildArguments(file, temp) ?? "(null)");

    foreach(int dpi in new[]{96,120,144,168,192}){
     foreach(int width in new[]{640,740,760,850,1080}){
      int pixels=width*dpi/96;
      var layout=ClientForm.Chrome(pixels,dpi);
      int available=pixels-layout.edge-layout.side-layout.pad*2;
      Check("client "+width+" @ "+dpi+" DPI reserves tools and scrollbar",available>=434*dpi/96);
     }
    }
    var longName=new string('a',47)+"😄"+new string('b',36)+".png";
    var compact=ClientForm.ShortFileName(longName,64);
    Check("abbreviation keeps extension and Unicode",compact.EndsWith(".png") && compact.Contains("…") &&
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(compact))==compact);
    Check("plain text in the inbox opens directly", ExplorerTarget.CanPreview(file, temp));
    string previewImage = Path.Combine(temp, "photo.JPEG");
    File.WriteAllBytes(previewImage, new byte[]{1});
    string program = Path.Combine(temp, "photo.jpg.exe");
    File.WriteAllBytes(program, new byte[]{1});
    Check("dragged photo batch retains first-seen order and ignores duplicate and folder paths",
      string.Join("|",ClientForm.DistinctFiles(new[]{previewImage,file,previewImage,temp})) == previewImage+"|"+file);
    Check("received images can open directly", ExplorerTarget.CanPreview(previewImage, temp));
    Check("programs and files outside inbox are located only",
        !ExplorerTarget.CanPreview(program, temp) && !ExplorerTarget.CanPreview(previewImage, Path.Combine(temp, "other")));
    File.Delete(file);
    Check("missing files cannot open directly", !ExplorerTarget.CanPreview(file, temp));
    Check("explorer falls back to the parent folder", ExplorerTarget.BuildArguments(file, temp) == "\"" + temp + "\"", ExplorerTarget.BuildArguments(file, temp) ?? "(null)");

    string missing = Path.Combine(temp, "missing", "nested", "gone.bin");
    Check("explorer falls back to the receive root", ExplorerTarget.BuildArguments(missing, temp) == "\"" + temp + "\"", ExplorerTarget.BuildArguments(missing, temp) ?? "(null)");
    Check("explorer returns null without any path", ExplorerTarget.BuildArguments("", "") == null, ExplorerTarget.BuildArguments("", "") ?? "(null)");

    // 手机端 prepare-upload 返回的是「fileId -> token 字符串」；只认对象形态会让令牌表恒空，
    // 每个文件都被记为发送失败且没有原因（用户报的『电脑发送文件到手机发送失败』）。
    var prepared = LocalSendService.ParsePreparedUpload("{\"sessionId\":\"s1\",\"files\":{\"f1\":\"t1\",\"f2\":\"t2\"}}");
    Check("prepare-upload reads the string token form", prepared != null && prepared.tokens.Count == 2 && prepared.tokens["f1"] == "t1", prepared == null ? "null" : prepared.tokens.Count + " tokens");
    var wrapped = LocalSendService.ParsePreparedUpload("{\"sessionId\":\"s2\",\"files\":{\"f3\":{\"token\":\"t3\"}}}");
    Check("prepare-upload still reads the object token form", wrapped != null && wrapped.tokens.Count == 1 && wrapped.tokens["f3"] == "t3", wrapped == null ? "null" : wrapped.tokens.Count + " tokens");
    Check("prepare-upload without a session is rejected", LocalSendService.ParsePreparedUpload("{\"files\":{}}") == null);

    // 剪贴板投递按对端类型分流：仅 iPhone 收 .txt 文件，其余（含无法判定）直接写剪贴板。
    var iphone = new LocalSendDevice { Model = "iPhone16,2", DeviceType = "mobile", Alias = "阿杰的 iPhone" };
    Check("iPhone peer receives a .txt file", PeerPlatform.ClipboardDelivery(iphone) == PeerPlatform.Delivery.TextFile);
    var pixel = new LocalSendDevice { Model = "Pixel 8 Pro", DeviceType = "mobile", Alias = "Pixel" };
    Check("non-apple peer writes the clipboard directly", PeerPlatform.ClipboardDelivery(pixel) == PeerPlatform.Delivery.TextEndpoint, PeerPlatform.ClipboardDelivery(pixel).ToString());
    Check("unknown peer defaults to the clipboard endpoint", PeerPlatform.ClipboardDelivery(new LocalSendDevice()) == PeerPlatform.Delivery.TextEndpoint);
    Check("iPad uses direct text", !PeerPlatform.IsIPhone("ipad-of-alice.local"));
    Check("a desktop named after an iPhone still uses direct text",
       !PeerPlatform.IsIPhone(new LocalSendDevice { DeviceType = "desktop", Alias = "iPhone backup" }));
    Check("Mac uses direct text", !PeerPlatform.IsIPhone("Bob 的 Mac mini"));
    Check("blank signals are not apple", !PeerPlatform.IsIPhone("", "   ", null));

    var hotspotDevice = LocalSendDevice.FromJson(
        "{\"fingerprint\":\"fixture\",\"capabilities\":[\"text\",\"penguin-hotspot-pair\"]}", "192.0.2.10");
    var otherDevice = LocalSendDevice.FromJson("{\"fingerprint\":\"fixture\"}", "192.0.2.10");
    Check("only devices advertising the hotspot capability can be selected for short-code pairing",
        hotspotDevice?.SupportsHotspotPairing == true && otherDevice?.SupportsHotspotPairing == false);

    var hotspot = new HotspotPhoneStore(temp);
    byte[] fixtureKey = new byte[32];
    for (int i = 0; i < fixtureKey.Length; i++) fixtureKey[i] = (byte)i;
    var phoneFingerprint = new string('7', 64);
    hotspot.Save("fixture phone", phoneFingerprint, fixtureKey);
    var restored = new HotspotPhoneStore(temp).Read();
    try {
     Check("hotspot trust survives a new store instance", restored?.Fingerprint == phoneFingerprint && restored.Name == "fixture phone");
     Check("hotspot key decrypts and is absent from the raw record",
        restored != null && restored.Key.AsSpan().SequenceEqual(fixtureKey) &&
        File.ReadAllBytes(Path.Combine(temp, "hotspot-phone")).AsSpan().IndexOf(fixtureKey) < 0);
    } finally {
     if (restored != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(restored.Key);
    }
    bool conflict = false;
    try { hotspot.Save("another phone", new string('8', 64), fixtureKey); }
    catch (InvalidOperationException) { conflict = true; }
    Check("changing paired phone requires explicit removal", conflict);
    hotspot.Forget();
    Check("unlink survives reopening the hotspot store", new HotspotPhoneStore(temp).Read() == null);

    var cadence = new HotspotAutoCadence();
    cadence.SetEnabled(true, 0);
    cadence.SetEnabled(true, 30_000);
    Check("hotspot automatic sync waits one minute", cadence.Begin(59_999) == null);
    var firstRound = cadence.Begin(60_000);
    Check("only one hotspot sync round may run at a time", firstRound != null && cadence.Begin(190_000) == null);
    cadence.Finish(firstRound);
    var delayed = cadence.Begin(190_000);
    cadence.Finish(delayed);
    Check("a late hotspot sync round does not replay missed ticks", delayed != null && cadence.Begin(190_001) == null);
    var running = cadence.Begin(250_000);
    cadence.SetEnabled(false, 250_001);
    Check("turning off hotspot sync invalidates pending work", running != null && !cadence.IsCurrent(running));

   // W-05: per-file results, retry bookkeeping, ".part" -> final name and SHA-256.
   try {
    string receive = Path.Combine(temp, "receive");
    Directory.CreateDirectory(receive);
    string longImage = new string('海', 235) + "🌕" + new string('图', 39) + ".jpg";
    string shortened = Path.GetFileName(LocalSendService.UniqueTargetIn(receive, longImage));
    Check("very long camera filename keeps extension and complete Unicode characters",
      shortened == new string('海',235) + ".jpg", shortened);
    Directory.CreateDirectory(Path.Combine(receive, "图像.jpg"));
    Check("same-name directory cannot block incoming image",
      Path.GetFileName(LocalSendService.UniqueTargetIn(receive, "图像.jpg")) == "图像 (1).jpg");
    string incoming = LocalSendService.UniqueTargetIn(receive, "photo.jpg");
    Check("a fresh file keeps its name", Path.GetFileName(incoming) == "photo.jpg", incoming);
    File.WriteAllText(incoming, "x");
    string second = LocalSendService.UniqueTargetIn(receive, "photo.jpg");
    Check("an existing file gets a (n) suffix instead of being overwritten", Path.GetFileName(second) == "photo (1).jpg", second);
    File.WriteAllText(second, "y");
    string third = LocalSendService.UniqueTargetIn(receive, "photo.jpg");
    Check("the suffix counter keeps going", Path.GetFileName(third) == "photo (2).jpg", third);

    string original = Path.Combine(receive, "original.txt");
    File.WriteAllText(original, "original");
    var sentEntry = TransferJournal.Record(new TransferResult {
     Direction = TransferDirection.Outbound, Path = original, Status = TransferStatus.Success
    });
    Check("removing an outbound row always keeps the original file",
     LocalSendRuntime.RemoveRecord(sentEntry, original, receive, _ => false) && File.Exists(original) &&
     !System.Linq.Enumerable.Contains(TransferJournal.Snapshot(), sentEntry));
    var receivedEntry = TransferJournal.Record(new TransferResult {
     Direction = TransferDirection.Inbound, Path = original, Status = TransferStatus.Success
    });
    Check("declining deletion keeps the received file and row",
     !LocalSendRuntime.RemoveRecord(receivedEntry, original, receive, _ => false) && File.Exists(original) &&
     System.Linq.Enumerable.Contains(TransferJournal.Snapshot(), receivedEntry));
    Check("confirmed deletion removes both file and row",
     LocalSendRuntime.RemoveRecord(receivedEntry, original, receive, _ => true) && !File.Exists(original) &&
     !System.Linq.Enumerable.Contains(TransferJournal.Snapshot(), receivedEntry));
    string outside = Path.Combine(temp, "outside.txt");
    File.WriteAllText(outside, "fixture");
    bool blocked = false;
    try { LocalSendRuntime.RemoveRecord(null, outside, receive, _ => true); }
    catch (IOException) { blocked = true; }
    Check("a path outside the receive folder cannot be deleted", blocked && File.Exists(outside));

    string finalTarget = Path.Combine(receive, "final.bin");
    string part = finalTarget + ".part";
    File.WriteAllText(part, "payload");
    string landed = LocalSendService.MoveToFinal(part, finalTarget);
    Check("the .part file becomes the final file", landed == finalTarget && !File.Exists(part) && File.ReadAllText(finalTarget) == "payload", landed);

    File.WriteAllText(part, "payload");
    File.WriteAllText(finalTarget, "already here");
    string retargeted = LocalSendService.MoveToFinal(part, finalTarget);
    Check("a file that appeared meanwhile is never overwritten",
        Path.GetFileName(retargeted) == "final (1).bin" && File.ReadAllText(finalTarget) == "already here" && File.ReadAllText(retargeted) == "payload", retargeted);

    string hashed = Path.Combine(temp, "hash.bin");
    File.WriteAllBytes(hashed, new byte[] { 1, 2, 3, 4, 5 });
    string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(hashed))).ToLowerInvariant();
    Check("SHA-256 is computed from the stream and matches the reference value", FileDigest.HashFile(hashed) == expected, FileDigest.HashFile(hashed));
    Check("a colon-separated hash from the wire is normalised", FileDigest.Normalize(expected.ToUpperInvariant().Insert(2, ":")) == expected);
    Check("a missing sender hash is reported honestly",
        TransferJournal.HashNote("", "") == "未能计算本机哈希。" && TransferJournal.HashNote(expected, "") == "发送端未提供哈希，仅记录本机哈希。");
    Check("byte sizes step through KB/MB instead of skipping the first unit",
        FileDigest.FormatBytes(512) == "512 B" && FileDigest.FormatBytes(1536) == "1.5 KB" &&
        FileDigest.FormatBytes(1024L * 1024) == "1 MB" && FileDigest.FormatBytes(3L * 1024 * 1024) == "3 MB",
        FileDigest.FormatBytes(1536) + " / " + FileDigest.FormatBytes(1024L * 1024));

    var failure = new FileOutcome { FileName = "half.bin", Bytes = 3, DurationMs = 12, Status = FileOutcomeStatus.Failed, Reason = "连接中断", LocalSha256 = expected };
    var row = TransferJournal.RecordInbound(failure);
    Check("a failed file becomes a retryable row", row != null && row.Status == TransferStatus.Failed && row.Retryable, row == null ? "null" : row.StatusText);
    string logLine = TransferJournal.LogLine(row);
    Check("the log line carries name/status/bytes/reason",
        logLine.StartsWith("desktop transfer result name=half.bin status=失败 bytes=3 reason=") && logLine.Contains("code=failed"), logLine);

    var successRow = TransferJournal.RecordInbound(new FileOutcome { FileName = "done.bin", Bytes = 9, DurationMs = 4, Status = FileOutcomeStatus.Success, LocalSha256 = expected });
    Check("a success row is not retryable", successRow != null && !successRow.Retryable && successRow.Status == TransferStatus.Success);
    Check("only a failed inbound row can be armed for a resend",
        !TransferJournal.ArmInboundRetry(successRow) && TransferJournal.ArmInboundRetry(row) && row.Status == TransferStatus.Waiting);

    var outbound = LocalSendService.OutboundResult(null, hashed, expected, FileOutcomeStatus.Failed, "上传中断", 7);
    var retried = TransferJournal.ApplyRetry(outbound, null);
    Check("a retry that fails again keeps the reason and counts the attempt",
        retried != null && retried.Status == TransferStatus.Failed && retried.Attempt == 2 && retried.Reason.Length > 0,
        retried == null ? "null" : retried.Attempt + " / " + retried.Reason);

    var cancelledInbound = TransferJournal.RecordInbound(new FileOutcome {
     FileName = "cancelled.bin", Bytes = 5, DurationMs = 3, Status = FileOutcomeStatus.Cancelled, Reason = "发送端取消"
    });
    Check("a cancelled file stays cancelled and is not retryable",
        cancelledInbound != null && cancelledInbound.Status == TransferStatus.Cancelled &&
        !cancelledInbound.Retryable && !TransferJournal.ArmInboundRetry(cancelledInbound));
    Check("the retry entry point refuses successful and cancelled rows",
        LocalSendRuntime.RetryTransfer(successRow).StartsWith("只重试失败的项") &&
        LocalSendRuntime.RetryTransfer(cancelledInbound).StartsWith("只重试失败的项"),
        LocalSendRuntime.RetryTransfer(successRow));

    var mixed = new List<TransferResult> {
     new TransferResult { FileName = "ok.bin", Bytes = 10, Status = TransferStatus.Success },
     new TransferResult { FileName = "bad.bin", Bytes = 20, Status = TransferStatus.Failed, Reason = "连接中断" },
     new TransferResult { FileName = "stop.bin", Bytes = 30, Status = TransferStatus.Cancelled },
     new TransferResult { FileName = "wait.bin", Bytes = 40, Status = TransferStatus.Waiting }
    };
    var summary = TransferJournal.Summarize(mixed);
    Check("the summary counts each file as success/failure/cancel/waiting",
        summary.Total == 4 && summary.Success == 1 && summary.Failed == 1 &&
        summary.Cancelled == 1 && summary.Waiting == 1 && summary.Bytes == 100,
        summary.LogLine("selfcheck"));
    Check("the summary exposes only failures as retryable",
        summary.Retryable == 1 && !mixed[0].Retryable && mixed[1].Retryable &&
        !mixed[2].Retryable && !mixed[3].Retryable);
    Check("the summary text shows success/failure/cancel counts and bytes in the Android layout",
        summary.Describe() == "传输汇总：成功 1 · 失败 1 · 取消 1 · 等待重发 1，共 4 个文件 / 100 B",
        summary.Describe());
    Check("the outbound batch summary log line is machine-readable",
        summary.LogLine("out").StartsWith("desktop transfer summary total=4 success=1 failed=1 cancelled=1 waiting=1") &&
        summary.LogLine("out").Contains("retryable=1") && summary.LogLine("out").EndsWith("dir=out"),
        summary.LogLine("out"));
   } catch (Exception checkError) {
    Check("W-05 checks threw", false, checkError.ToString());
   }
   // W-05 end-to-end: drive the real TLS receive path headlessly, the same endpoints the phone uses.
   try {
    string stateDir = Path.Combine(temp, "e2e-state");
    Check("abandoned approvals expire but active uploads survive the idle deadline",
     LocalSendService.Expired(300000, false) && !LocalSendService.Expired(299999, false)
     && !LocalSendService.Expired(300001, true));
    string recvDir = Path.Combine(temp, "e2e-receive");
    var outcomes = new List<FileOutcome>();
    string senderJson = "{\"alias\":\"selfcheck\",\"version\":\"2.1\",\"deviceModel\":\"selfcheck\",\"deviceType\":\"mobile\",\"fingerprint\":\""
        + new string('c', 64) + "\",\"port\":53317,\"protocol\":\"https\"}";
    string api = LocalSendDevice.ApiPrefix;

    string Exchange(int port, string path, string body, out int status, byte[] binary = null, bool extended = false) {
     status = 0;
     using (var tcp = new System.Net.Sockets.TcpClient()) {
      tcp.Connect(System.Net.IPAddress.Loopback, port);
      using (var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (a, b, c, d) => true)) {
       ssl.AuthenticateAsClient("127.0.0.1");
       byte[] payload = binary ?? Encoding.UTF8.GetBytes(body ?? "");
       string head = "POST " + path + " HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: "
           + payload.Length + (extended ? "\r\nX-Seesea-Confirm: 90" : "") + "\r\nConnection: close\r\n\r\n";
       byte[] headBytes = Encoding.ASCII.GetBytes(head);
       ssl.Write(headBytes, 0, headBytes.Length);
       if (payload.Length > 0) ssl.Write(payload, 0, payload.Length);
       ssl.Flush();
       var reader = new StreamReader(ssl, Encoding.UTF8);
       string firstLine = reader.ReadLine() ?? "";
       string[] statusParts = firstLine.Split(' ');
       int code;
       if (statusParts.Length > 1 && int.TryParse(statusParts[1], out code)) status = code;
       int length = 0;
       string headerLine;
       while ((headerLine = reader.ReadLine()) != null && headerLine.Length > 0) {
        if (headerLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(headerLine.Substring(15).Trim(), out length);
       }
       var chars = new char[length];
       int read = 0;
       try {
        while (read < length) {
         int chunk = reader.Read(chars, read, length - read);
         if (chunk <= 0) break;
         read += chunk;
        }
       } catch (IOException) {
        // Some responses close with RST; the status line is all the test needs.
       }
       return new string(chars, 0, read);
      }
     }
    }

    using (var service = new LocalSendService(stateDir, "w05-selfcheck", recvDir, 53917) { LoopbackOnly = true }) {
     service.FileCompleted += outcome => { lock (outcomes) outcomes.Add(outcome); };
     service.Start();
     int port = service.Port;
     int peerEvents = 0;
     service.PeersChanged += () => peerEvents++;
     var first = new LocalSendDevice { Host="127.0.0.1", Port=53791, Fingerprint="first" };
     var replaced = new LocalSendDevice { Host=first.Host, Port=first.Port, Fingerprint="second" };
     service.Register(first);
     service.Register(replaced);
     service.Register(replaced);
     Check("identity replacement hides stale peer without duplicate notifications",
           service.Peers.Count==1 && service.Peers[0]==replaced && peerEvents==2);
     service.Register(new LocalSendDevice { Host=first.Host, Port=53792, Fingerprint="other" });
     service.PrunePeers(Environment.TickCount64);
     Check("separate ports survive discovery refresh", service.Peers.Count==2);
     service.PrunePeers(Environment.TickCount64+45001);
     Check("offline peers expire together and notify once", service.Peers.Count==0 && peerEvents==4);
     Check("the self-check service binds its own port instead of 53317", port == 53917, port.ToString());
     string day = Path.Combine(recvDir, DateTime.Now.ToString("yyyy-MM-dd"));
     string content = "w05 e2e payload";
     string contentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
     string zeroHash = new string('0', 64);

     string Prepare(string fileName, string sha256, out string sessionId, out string token) {
      sessionId = "";
      token = "";
      string body = "{\"info\":" + senderJson + ",\"files\":{\"f1\":{\"id\":\"f1\",\"fileName\":\"" + fileName + "\",\"size\":"
          + Encoding.UTF8.GetByteCount(content) + ",\"fileType\":\"text/plain\",\"sha256\":" + (sha256 == null ? "null" : "\"" + sha256 + "\"") + "}}}";
      int prepStatus;
      string response = Exchange(port, api + "/prepare-upload", body, out prepStatus);
      var prepared = LocalSendService.ParsePreparedUpload(response);
      if (prepared != null) {
       sessionId = prepared.sessionId ?? "";
       if (prepared.tokens != null) prepared.tokens.TryGetValue("f1", out token);
      }
      return response;
     }

     FileOutcome LastOutcome() {
      lock (outcomes) return outcomes.Count == 0 ? null : outcomes[outcomes.Count - 1];
     }

     bool textReceived = false;
     service.TextReceived += (_, _) => textReceived = true;
     Exchange(port, api + "/text", "{\"text\":\"test\"}", out int unconfigured);
     Check("no confirmation handler denies text", unconfigured == 403 && !textReceived);
     service.ConfirmReceive = _ => false;
     Prepare("denied.txt", contentHash, out string refused, out string deniedToken);
     Check("rejecting a request issues no upload token", string.IsNullOrEmpty(refused) && string.IsNullOrEmpty(deniedToken));
     service.ConfirmReceive = offer => offer.Host == "127.0.0.1";
     Exchange(port, api + "/text", "{\"text\":\"test\"}", out int allowed);
     Check("approved text delivered", allowed == 200 && textReceived);
     var android = new LocalSendDevice { Alias = "Pixel", Model = "Pixel", Host = "127.0.0.1",
         Port = port, Fingerprint = service.Fingerprint };
     string actual = null;
     service.TextReceived += (_, value) => actual = value;
     string largeClip = "跨端\n\"粘贴\"💬" + new string('语', 20000);
     Check("Android clipboard bypasses file transfer for long Unicode text",
       service.SendText(android, largeClip) && actual == largeClip && outcomes.Count == 0);
     Action<LocalSendDevice, string> failClipboard = (_, _) => throw new IOException("busy");
     service.TextReceived += failClipboard;
     Check("clipboard write failure is not acknowledged or converted to a text file",
       !service.SendText(android, "busy") && outcomes.Count == 0);
     service.TextReceived -= failClipboard;
     Check("Windows reserved and invalid names are normalized",
       Path.GetFileName(LocalSendService.UniqueTargetIn(day, "CON.txt")) == "_CON.txt" &&
       Path.GetFileName(LocalSendService.UniqueTargetIn(day, "拍摄12:10.jpg")) == "拍摄12_10.jpg");
     // 1. matching hash: the file lands under its final name with the same SHA-256.
     string sid, tok;
     Prepare("e2e-ok.txt", contentHash, out sid, out tok);
     int okStatus;
     Exchange(port, api + "/upload?sessionId=" + sid + "&fileId=f1&token=" + tok, content, out okStatus);
     var landed = LastOutcome();
     string okPath = Path.Combine(day, "e2e-ok.txt");
     Check("the real upload path stores the file and reports success",
         okStatus == 200 && landed != null && landed.Status == FileOutcomeStatus.Success && File.Exists(okPath) && landed.LocalSha256 == contentHash,
         okStatus + " / " + (landed == null ? "no outcome" : landed.Status + " " + landed.LocalSha256));
     Check("the real upload path leaves no .part file behind", !File.Exists(okPath + ".part") && landed != null && !string.IsNullOrEmpty(landed.Path));
     string okText = landed != null && File.Exists(okPath) ? File.ReadAllText(okPath) : "";
     Check("the received bytes match what was uploaded", okText == content, okText);

     // 2. declared hash mismatch: fail loudly, answer 500, delete the bytes.
     Prepare("e2e-bad.txt", zeroHash, out sid, out tok);
     int badStatus;
     Exchange(port, api + "/upload?sessionId=" + sid + "&fileId=f1&token=" + tok, content, out badStatus);
     var badOutcome = LastOutcome();
     string badPath = Path.Combine(day, "e2e-bad.txt");
     Check("a declared-hash mismatch fails the file, deletes it and answers 500",
         badStatus == 500 && badOutcome != null && badOutcome.Status == FileOutcomeStatus.Failed
         && (badOutcome.Reason ?? "").Contains("哈希不一致") && !File.Exists(badPath) && !File.Exists(badPath + ".part"),
         badStatus + " / " + (badOutcome == null ? "no outcome" : badOutcome.Reason));

     // 3. /cancel mid-session: stop the upload, keep nothing on disk.
     Prepare("e2e-cancel.txt", contentHash, out sid, out tok);
     int cancelStatus;
     Exchange(port, api + "/cancel?sessionId=" + sid, "{}", out cancelStatus);
     int cancelUploadStatus;
     Exchange(port, api + "/upload?sessionId=" + sid + "&fileId=f1&token=" + tok, content, out cancelUploadStatus);
     var cancelOutcome = LastOutcome();
     string cancelPath = Path.Combine(day, "e2e-cancel.txt");
     Check("a cancelled session stops the upload and leaves no file or .part",
         cancelStatus == 200 && cancelUploadStatus == 403 && cancelOutcome != null && cancelOutcome.Status == FileOutcomeStatus.Cancelled
         && !File.Exists(cancelPath) && !File.Exists(cancelPath + ".part"),
         cancelStatus + " / " + cancelUploadStatus + " / " + (cancelOutcome == null ? "no outcome" : cancelOutcome.Status.ToString()));

     // 4. an existing name must never be overwritten: the new file gets a suffix.
     Directory.CreateDirectory(day);
     File.WriteAllText(Path.Combine(day, "e2e-dup.txt"), "first");
     Prepare("e2e-dup.txt", contentHash, out sid, out tok);
     int dupStatus;
     Exchange(port, api + "/upload?sessionId=" + sid + "&fileId=f1&token=" + tok, content, out dupStatus);
     var dupOutcome = LastOutcome();
     Check("an existing name is kept and the new file gets a suffix",
         dupStatus == 200 && dupOutcome != null && dupOutcome.Status == FileOutcomeStatus.Success
         && Path.GetFileName(dupOutcome.Path ?? "") == "e2e-dup (1).txt"
         && File.ReadAllText(Path.Combine(day, "e2e-dup.txt")) == "first",
         dupOutcome == null ? "no outcome" : dupOutcome.Path);
     android.Model = "iPhone";
     var beforeFile = outcomes.Count;
     Check("iPhone clipboard uses a UTF-8 text file",
       service.SendText(android, "苹果手机") &&
       SpinWait.SpinUntil(() => { lock (outcomes) return outcomes.Count == beforeFile + 1; }, 2000) &&
       outcomes[^1].FileName.EndsWith(".txt") && File.ReadAllText(outcomes[^1].Path) == "苹果手机");
     // Android stages photos as application/octet-stream, with a UTF-8 name and SHA-256.
     using var art = typeof(SelfCheck).Assembly.GetManifestResourceStream("SeeseaStanding.png");
     using var image = new MemoryStream();
     art.CopyTo(image);
     byte[] png = image.ToArray();
     string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();
     string fileOffer = "{\"info\":" + senderJson + ",\"files\":{\"file-0\":{\"id\":\"file-0\",\"fileName\":\"截图 一.png\",\"size\":"
        + png.Length + ",\"fileType\":\"application/octet-stream\",\"sha256\":\"" + digest + "\"}}}";
     foreach (int refusal in new[]{403,408,409}) {
      service.ConfirmReceive = offer => { offer.Refusal = refusal; return false; };
      var denied = Exchange(port, api + "/prepare-upload", fileOffer, out int rejected);
      Check("photo rejection " + refusal + " issues no token", rejected == refusal && !denied.Contains("token"));
     }
     service.ConfirmReceive = offer => offer.Host == "127.0.0.1" && offer.Files.Length == 1 &&
       offer.Files[0] == ("截图 一.png", (long)png.Length) && offer.Sha256 == digest;
     var photo = LocalSendService.ParsePreparedUpload(Exchange(port, api + "/prepare-upload", fileOffer, out int photoPrep));
     Check("photo approval issues token", photoPrep == 200 && photo?.tokens?.ContainsKey("file-0") == true);
     if (photo != null) {
      string route = api + "/upload?sessionId=" + photo.sessionId + "&fileId=file-0&token=" + photo.tokens["file-0"];
      Exchange(port, route, null, out int photoStatus, png);
      Check("PNG bytes and original Unicode filename survive approved upload", photoStatus == 200 &&
         File.ReadAllBytes(Path.Combine(day, "截图 一.png")).AsSpan().SequenceEqual(png));
     }
     Check("received files leave no staging artifacts",
       Directory.GetFiles(day, "*.part").Length == 0);
     // Android requests one extended approval for the whole batch, including duplicate names.
     var approvePhoto = service.ConfirmReceive;
     int approvals = 0;
     service.ConfirmReceive = offer => {
      Interlocked.Increment(ref approvals);
      return offer.ConfirmMs == 90000 && offer.Files.Length == 2;
     };
     var video = new byte[2 * 1024 * 1024 + 17];
     new Random(29).NextBytes(video);
     string videoDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(video));
     string batchEntry = "\"fileName\":\"测试视频.mp4\",\"fileType\":\"video/mp4\",\"size\":" + video.Length +
         ",\"sha256\":\"" + videoDigest + "\"";
     var batch = "{\"info\":" + senderJson + ",\"files\":{\"a\":{" + batchEntry + "},\"b\":{" + batchEntry + "}}}";
     var plan = LocalSendService.ParsePreparedUpload(Exchange(port, api + "/prepare-upload", batch,
         out int batchStatus, extended: true));
     Check("Android batch negotiates one 90-second confirmation", batchStatus == 200 &&
         approvals == 1 && plan?.tokens.Count == 2);
     if (plan != null) {
      foreach (var item in plan.tokens) {
       string endpoint = api + "/upload?sessionId=" + plan.sessionId + "&fileId=" + item.Key + "&token=" + item.Value;
       Exchange(port, endpoint, null, out int uploaded, video);
       Check("approved video payload " + item.Key, uploaded == 200);
      }
      string[] matches = Directory.GetFiles(day, "*.mp4");
      Check("duplicate video names never overwrite each other", matches.Length == 2 &&
          Array.TrueForAll(matches, path => File.ReadAllBytes(path).AsSpan().SequenceEqual(video)) &&
          Directory.GetFiles(day, "*.part").Length == 0 && approvals == 1);
     }
     service.ConfirmReceive = approvePhoto;
     var nextPhoto = LocalSendService.ParsePreparedUpload(Exchange(port, api + "/prepare-upload", fileOffer, out _));
     using var stalled = new System.Net.Sockets.TcpClient("127.0.0.1", port);
     using var tls = new System.Net.Security.SslStream(stalled.GetStream(), false, (_,_,_,_) => true);
     tls.AuthenticateAsClient("localhost");
     string partialRoute = api + "/upload?sessionId=" + nextPhoto.sessionId + "&fileId=file-0&token=" + nextPhoto.tokens["file-0"];
     tls.Write(Encoding.ASCII.GetBytes($"POST {partialRoute} HTTP/1.1\r\nHost: localhost\r\nContent-Length: {png.Length}\r\n\r\n"));
     tls.Write(png,0,1);
     int completed;
     lock(outcomes) completed = outcomes.Count;
     Check("partial upload is staged before switch-off", SpinWait.SpinUntil(()=>Directory.GetFiles(day, "*.part").Length==1,3000));
     service.Stop();
     Check("switch-off aborts blocked TLS and cleans the partial file", SpinWait.SpinUntil(()=>{
      lock(outcomes) return outcomes.Count>completed && outcomes[^1].Status==FileOutcomeStatus.Cancelled &&
       Directory.GetFiles(day, "*.part").Length==0;
     },3000));
    }
    var config = DesktopSettings.Load(temp);
    Check("save trimmed alias",config.Rename("  海边的电脑  "));
    Check("reject blank or oversized alias",!config.Rename("  ") && !config.Rename(new string('x',33)));
    Check("alias survives restart",DesktopSettings.Load(temp).DeviceAlias=="海边的电脑");
    config.NearbyEnabled = false;
    config.Save();
    LocalSendRuntime.Start(temp,"selfcheck",0,DesktopSettings.Load(temp).NearbyEnabled);
    Check("disabled cold start creates no listener",LocalSendRuntime.Paused && !LocalSendRuntime.Running && LocalSendRuntime.Port==0);
    try {
     LocalSendRuntime.Resume();
     var token = LocalSendRuntime.Lifetime;
     int oldPort=LocalSendRuntime.Port;
     string oldFingerprint=LocalSendRuntime.Fingerprint;
     LocalSendRuntime.Pause();
     bool closed=false;
     try {using var client=new System.Net.Sockets.TcpClient("127.0.0.1",oldPort);}
     catch(System.Net.Sockets.SocketException) {closed=true;}
     Check("off rejects new TCP connections and invalidates the previous session",oldPort>0 && closed && token.IsCancellationRequested && LocalSendRuntime.Peers.Count==0);
     LocalSendRuntime.Resume();
     Check("resume uses a fresh service and preserves identity",LocalSendRuntime.Port>0 && !LocalSendRuntime.Lifetime.IsCancellationRequested && LocalSendRuntime.Fingerprint==oldFingerprint);
    } finally {
     LocalSendRuntime.Stop();
    }
   } catch (Exception e2eError) {
    Check("W-05 end-to-end receive test threw", false, e2eError.ToString());
   }
   // Repaint only the button foreground over a black buffer, as happens on partial redraw.
   foreach (int dpi in new[] { 96, 120, 144, 168, 192 })
   foreach (var color in new[] { System.Drawing.Color.White, System.Drawing.Color.FromArgb(30,35,45) }) {
    using var parent = new System.Windows.Forms.Panel { BackColor = color };
    using var chip = new Chip { Width=140*dpi/96, Height=46*dpi/96, Fill=System.Drawing.Color.CornflowerBlue };
    parent.Controls.Add(chip);
    using var bitmap = new System.Drawing.Bitmap(chip.Width,chip.Height);
    bitmap.SetResolution(dpi,dpi);
    using var graphics = System.Drawing.Graphics.FromImage(bitmap);
    graphics.Clear(System.Drawing.Color.Black);
    using var paintArgs = new System.Windows.Forms.PaintEventArgs(graphics,chip.ClientRectangle);
    typeof(Chip).GetMethod("OnPaint",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
       .Invoke(chip, new object[] { paintArgs });
    Check("pill corners match parent on isolated repaint " + color.Name + " at " + dpi + " dpi",
       bitmap.GetPixel(1,1).ToArgb()==color.ToArgb() && bitmap.GetPixel(chip.Width-2,chip.Height-2).ToArgb()==color.ToArgb()
       && bitmap.GetPixel(chip.Width/2,chip.Height/2).ToArgb()==System.Drawing.Color.CornflowerBlue.ToArgb());
   }
   // M-66B: the real Windows sender against a mock TLS peer that injects HTTP 500, then retry
   // only the failed row, then a cancelled batch. Also verifies the declared per-file SHA-256.
   try {
    SenderSelfCheck.Run(temp, Check);
   } catch (Exception senderError) {
    Check("M-66B sender end-to-end test threw", false, senderError.ToString());
   }
   } catch (Exception error) {
    Check("unexpected exception", false, error.ToString());
   } finally {
    try { Directory.Delete(temp, true); } catch (Exception) { }
   }

   lines.Add(failures == 0 ? "SELF-CHECK OK" : "SELF-CHECK FAILED: " + failures);
   try { File.WriteAllLines(outputPath, lines); } catch (Exception) { }
   return failures == 0 ? 0 : 1;
  }
 }
}
