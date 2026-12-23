// SPDX-License-Identifier: LGPL-2.1-or-later
// Manual LocalSend transport for the desktop client.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Penguin.ClipboardSync {
 internal static class LocalSendRuntime {
  static volatile LocalSendService service;
  internal static CancellationToken Lifetime => service?.Lifetime ?? new CancellationToken(true);
  internal static Func<LocalSendService.Offer,bool> ConfirmReceive;
  internal static void SetBrowsing(bool visible) => service?.SetBrowsing(visible);
  internal static void RefreshDiscovery() => service?.RefreshDiscovery();
  internal static void Rename(string value) {
   lastDeviceName = value;
   service?.Rename(value);
  }
  static string receivedDirectory;

  /// <summary>Last clipboard text accepted from a peer; the UI uses it to avoid echoing it back.</summary>
  internal static string LastText { get; private set; } = "";

  internal static string ReceivedDirectory => receivedDirectory;

  internal static bool Running => service != null;

  /// <summary>True after the user paused receiving; sending is still unavailable until resumed.</summary>
  internal static bool Paused { get; private set; }

  /// <summary>Port the LocalSend endpoint actually bound to (0 when stopped).</summary>
  internal static int Port => service?.Port ?? 0;

  internal static bool IsLoopback => lastPort == 0;
  static string lastStateDirectory = "";
  static string lastDeviceName = "";
  static int lastPort = LocalSendDevice.DefaultPort;

  internal static string Status => service?.Status ?? (Paused ? "已暂停" : "未启动");

  /// <summary>Fingerprint of the same identity LocalSend uses for discovery and transfers.</summary>
  internal static string Fingerprint => service?.Fingerprint ?? "";

  internal static event Action PeersChanged;
  internal static event Action<string, string, CancellationToken> TextReceived;
  internal static event Action<string> FileReceived;
  /// <summary>Raised for every finished file (success, failure or cancel) so the list can refresh.</summary>
  internal static event Action<TransferResult> TransferRecorded;
  internal static event Action StatusChanged;

  /// <param name="port">0 binds an ephemeral port; tests use it so a running app keeps 53317.</param>
  internal static void Start(string stateDirectory, string deviceName, int port = LocalSendDevice.DefaultPort, bool enabled = true) {
   lastStateDirectory = stateDirectory;
   lastDeviceName = deviceName;
   lastPort = port;
   Paused = !enabled;
   StartCore();
  }

  /// <summary>Stops discovery/receiving so no peer can push anything until <see cref="Resume"/>.</summary>
  internal static void Pause() {
   Paused = true;
   Stop();
  }

  internal static void Resume() {
   if (service != null) return;
   Paused = false;
   StartCore();
  }

  internal static void StartCore() {
   if (service != null) return;
   // Failed clipboard temp files are deleted by their sender; keep a retry copy first.
   TransferJournal.PrepareRetryRoot(Path.Combine(lastStateDirectory, "retry"));
   // Files land on the desktop so they are impossible to miss after a transfer.
   string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
   if (string.IsNullOrEmpty(desktop)) {
    desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
   }
   receivedDirectory = Path.Combine(Path.Combine(desktop, "企鹅互联"), "接收文件");
   if (lastPort == 0) receivedDirectory = Path.Combine(lastStateDirectory, "received");
   if (Paused || (lastPort != 0 && !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())) return;
   try {
    var started = new LocalSendService(Path.Combine(lastStateDirectory, "localsend"), lastDeviceName, receivedDirectory, lastPort) { LoopbackOnly = lastPort == 0 };
    started.ConfirmReceive = offer => service == started && ConfirmReceive?.Invoke(offer) == true;
    started.ReceiveProgress += (id, fraction, success) => DesktopTransferNotifications.Update("receive:" + id, false, fraction, success);
    started.FileReceived += path => {
     Trace("received " + path);
     try { FileReceived?.Invoke(path); } catch (Exception) { }
    };
    started.FileCompleted += outcome => {
     // W-05: one journal row per file, including failures the old code dropped silently.
     var row = TransferJournal.RecordInbound(outcome);
     if (row == null) return;
     Trace("transfer " + row.StatusText + " " + row.FileName + " " + row.Bytes + "B " + row.DurationText +
         (string.IsNullOrEmpty(row.Reason) ? "" : " · " + row.Reason));
     try { TransferRecorded?.Invoke(row); } catch (Exception) { }
    };
    started.TextReceived += (peer, text) => {
     var receive = TextReceived ?? throw new InvalidOperationException("接收窗口不可用");
     receive(peer?.Alias ?? "设备", text, started.Lifetime);
     LastText = text;
    };
    started.PeersChanged += () => { try { PeersChanged?.Invoke(); } catch (Exception) { } };
    started.StatusChanged += status => { try { StatusChanged?.Invoke(); } catch (Exception) { } };
    service = started;
    started.Start();
    Trace("started; received dir = " + receivedDirectory);
   } catch (Exception error) {
    Debug.WriteLine("LocalSend start failed: " + error);
    Stop();
   }
  }

  internal static void Stop() {
   var current = service;
   service = null;
   try { current?.Dispose(); } catch (Exception) { }
  }

  internal static IReadOnlyList<LocalSendDevice> Peers {
   get {
    var svc = service;
    if (svc == null) return Array.Empty<LocalSendDevice>();
    return new List<LocalSendDevice>(svc.Peers);
   }
  }

  internal static Func<LocalSendDevice, bool> CaptureClipboardSend() {
   var lifetime = Lifetime;
   try {
    if (System.Windows.Forms.Clipboard.ContainsImage()) {
     using var image = System.Windows.Forms.Clipboard.GetImage();
     if (image == null) return null;
     using var stream = new MemoryStream();
     image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
     byte[] png = stream.ToArray();
     return peer => SendClipboardImage(peer, png, lifetime);
    }
    string text = System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : "";
    return string.IsNullOrEmpty(text) ? null : peer => SendText(peer, text, lifetime);
   } catch (Exception error) {
    Trace("could not read clipboard: " + error.Message);
    return null;
   }
  }

  internal static bool SendClipboardImage(LocalSendDevice peer, byte[] png, CancellationToken lifetime) {
   if (lifetime.IsCancellationRequested) return false;
   string directory = Path.Combine(Path.GetTempPath(), "penguin-clipboard-" + Guid.NewGuid().ToString("N"));
   string path = Path.Combine(directory, "clipboard.png");
   try {
    Directory.CreateDirectory(directory);
    File.WriteAllBytes(path, png);
    return SendFiles(peer, new[] { path }, null, null, lifetime).Sent == 1;
   } catch (Exception error) {
    Trace("could not send clipboard image: " + error.Message);
    return false;
   } finally {
    try { File.Delete(path); Directory.Delete(directory); } catch (IOException) { }
   }
  }

  internal static bool SendText(LocalSendDevice peer, string text, CancellationToken lifetime = default) {
   var svc = service;
   if (lifetime.IsCancellationRequested) return false;
   if (svc == null || peer == null || string.IsNullOrEmpty(text)) return false;
   string id = Guid.NewGuid().ToString("N");
   bool sent = false;
   DesktopTransferNotifications.Update(id, true, null);
   try {
    sent = svc.SendText(peer, text, (_, fraction) => DesktopTransferNotifications.Update(id, true, fraction));
    return sent;
   } catch (Exception error) {
    Trace("send text failed: " + error.Message);
    return false;
   } finally {
    DesktopTransferNotifications.Update(id, true, sent ? 1 : null, sent);
   }
  }

  /// <summary>How many journal rows the UI shows; retry actions only touch this same window.</summary>
  internal const int VisibleTransfers = 30;

  internal static LocalSendService.SendResult SendFiles(LocalSendDevice peer, IReadOnlyList<string> files) {
   return SendFiles(peer, files, null, null);
  }

  /// <summary>
  /// New send with an optional per-file progress callback and a cancellation probe. The probe is
  /// checked between files and during streaming. Unfinished files become
  /// 「已取消」 rows and are never offered for retry.
  /// </summary>
  internal static LocalSendService.SendResult SendFiles(
      LocalSendDevice peer, IReadOnlyList<string> files, Action<string, double> progress, Func<bool> cancelled, CancellationToken lifetime = default, Action awaitingApproval = null) {
   var result = SendFilesCore(peer, files, progress, cancelled, lifetime, awaitingApproval);
   RecordOutbound(result);
   return result;
  }

  static void RecordOutbound(LocalSendService.SendResult result) {
   if (result == null || result.Files == null || result.Files.Count == 0) return;
   foreach (var row in result.Files) {
    // A transient clipboard file is deleted by the caller's finally block; retain failures now.
    if (row.Status == TransferStatus.Failed) TransferJournal.RetainOutboundCopy(row);
    TransferJournal.Record(row);
    try { TransferRecorded?.Invoke(row); } catch (Exception) { }
   }
   // One batch, one summary: every file is already its own success/failure/cancel row.
   TransferJournal.AppendLog(TransferJournal.Summarize(result.Files).LogLine("out"));
  }

  /// <summary>
  /// Transfer files without recording them, so「重试」can fold the outcome into the row the user
  /// clicked (attempt count and reason stay on the same line) instead of adding a duplicate.
  /// </summary>
  static LocalSendService.SendResult SendFilesCore(
      LocalSendDevice peer, IReadOnlyList<string> files, Action<string, double> progress = null, Func<bool> cancelled = null, CancellationToken lifetime = default, Action awaitingApproval = null) {
   var svc = service;
   if (lifetime.IsCancellationRequested) return new LocalSendService.SendResult { Cancelled = true };
   if (svc != null && peer != null && files != null && files.Count > 0) {
    string id = Guid.NewGuid().ToString("N");
    bool sent = false;
    DesktopTransferNotifications.Update(id, true, null);
    try {
     var result = svc.SendFiles(peer, files, (name, fraction) => {
      DesktopTransferNotifications.Update(id, true, fraction);
      progress?.Invoke(name, fraction);
     }, cancelled, awaitingApproval);
     sent = result.Sent == files.Count;
     return result;
    }
    catch (Exception error) {
     if (svc.Lifetime.IsCancellationRequested) {
      var cancelledResult = new LocalSendService.SendResult { Cancelled = true };
      foreach (var file in files)
       cancelledResult.Files.Add(LocalSendService.OutboundResult(peer, file, "", FileOutcomeStatus.Cancelled, "已关闭多端互联。"));
      return cancelledResult;
     }
     var failure = new LocalSendService.SendResult();
     failure.AddFailure(files, "无法开始传输。" + error.Message);
     foreach (var file in files)
      failure.Files.Add(LocalSendService.OutboundResult(peer, file, FileDigest.TryHashFile(file), FileOutcomeStatus.Failed, "无法开始传输。" + error.Message));
     Trace("send files failed: " + error.Message);
     return failure;
    } finally {
     DesktopTransferNotifications.Update(id, true, sent ? 1 : null, sent);
    }
   }
   var unavailable = new LocalSendService.SendResult();
   unavailable.AddFailure(files ?? Array.Empty<string>(), "多端互联未运行，或没有可发送的文件。");
   return unavailable;
  }

  /// <summary>Rows for「最近传输」, newest first.</summary>
  internal static IReadOnlyList<TransferResult> Transfers(int max) => TransferJournal.Snapshot(max);

  static int retryBatchRunning;

  /// <summary>Failed outbound rows inside the visible window; the UI shows this count on the batch button.</summary>
  internal static int RetryableOutboundCount() {
   int count = 0;
   foreach (var row in TransferJournal.Snapshot(VisibleTransfers)) {
    if (row != null && row.Direction == TransferDirection.Outbound && row.Retryable) count++;
   }
   return count;
  }

  /// <summary>
  /// Retry exactly one failed row. Outbound rows are resent on a background thread; inbound rows
  /// cannot be pulled by the receiver, so the row is armed and waits for the phone to send again.
  /// Returns a short message the UI shows next to the list.
  /// </summary>
  internal static string RetryTransfer(TransferResult row) {
   if (row == null) return "请先在列表里选中一个失败项。";
   if (!row.Retryable) return "只重试失败的项；这一项是「" + row.StatusText + "」。";
   if (!Running) return "请先开启多端互联。";
   if (row.Direction == TransferDirection.Inbound) return RetryOne(row);
   new Thread(() => RetryOne(row)) { IsBackground = true, Name = "penguin-transfer-retry" }.Start();
   return "正在重试 " + row.FileName + "（第 " + (row.Attempt + 1).ToString() + " 次）…";
  }

  /// <summary>
  /// 「只重试失败项（N）」: resend every failed outbound row in the visible window, one at a time.
  /// Successful and cancelled rows are never touched; a single failed row keeps the same journal
  /// line and only increments its attempt count. Pass <paramref name="waitForCompletion"/> from the
  /// self-check so the mock peer can assert the exact uploads before the process exits.
  /// </summary>
  internal static string RetryFailedTransfers(bool waitForCompletion = false) {
   if (!Running) return "请先开启多端互联。";
   if (Interlocked.CompareExchange(ref retryBatchRunning, 1, 0) != 0) return "正在重试失败项，请稍候…";
   var rows = new List<TransferResult>();
   foreach (var row in TransferJournal.Snapshot(VisibleTransfers)) {
    if (row != null && row.Direction == TransferDirection.Outbound && row.Retryable) rows.Add(row);
   }
   if (rows.Count == 0) {
    Interlocked.Exchange(ref retryBatchRunning, 0);
    return "没有可重试的失败项；成功与取消的项不会重发。";
   }
   if (waitForCompletion) {
    RunRetryBatch(rows);
    return "已重试 " + rows.Count + " 个失败项；成功的项没有重发。";
   }
   new Thread(() => RunRetryBatch(rows)) { IsBackground = true, Name = "penguin-transfer-retry-failed" }.Start();
   return "正在重试 " + rows.Count + " 个失败项；成功的项不会重发。";
  }

  static void RunRetryBatch(IReadOnlyList<TransferResult> rows) {
   try {
    var lifetime = Lifetime;
    foreach (var row in rows) {
     if (lifetime.IsCancellationRequested) break;
     if (row == null || !row.Retryable) continue;
     RetryOne(row);
    }
    TransferJournal.AppendLog(TransferJournal.Summarize(rows).LogLine("retry"));
   } finally {
    Interlocked.Exchange(ref retryBatchRunning, 0);
   }
  }

  static string RetryOne(TransferResult row) {
   if (row == null) return "请先在列表里选中一个失败项。";
   if (!row.Retryable) return "只重试失败的项；这一项是「" + row.StatusText + "」。";
   try {
    if (row.Direction == TransferDirection.Inbound) {
     if (!TransferJournal.ArmInboundRetry(row)) return "这一项无法重试。";
     return "已登记重试第 " + (row.Attempt + 1).ToString() + " 次：接收端不能主动拉取，请在手机上重新发送同一文件。";
    }
    var peer = row.Peer;
    string path = row.RetryPath;
    if (peer == null || string.IsNullOrEmpty(path)) {
     TransferJournal.FailRetry(row, "缺少设备或源文件信息，无法重试。");
     return "缺少设备信息，无法重试。";
    }
    if (!File.Exists(path)) {
     TransferJournal.FailRetry(row, "源文件已不存在：" + path);
     return "源文件已不在了，无法重试。";
    }
    var result = SendFilesCore(peer, new[] { path }, null, null);
    TransferResult fresh = result != null && result.Files.Count > 0 ? result.Files[0] : null;
    TransferJournal.ApplyRetry(row, fresh);
    return "已重试 " + row.FileName + "（第 " + row.Attempt + " 次）：" + row.StatusText + "。";
   } catch (Exception error) {
    TransferJournal.FailRetry(row, "重试失败：" + error.Message);
    return "重试失败：" + error.Message;
   } finally {
    try { TransferRecorded?.Invoke(row); } catch (Exception) { }
   }
  }

  // Only confirmed downloads in our receive directory can be deleted from disk.
  // Outgoing paths always belong to the sender, even if the file lives in the inbox.
  internal static bool RemoveRecord(TransferResult record, string path, string receivedDirectory, Func<string,bool> confirm) {
   bool received = record == null || (record.Direction == TransferDirection.Inbound && record.Status == TransferStatus.Success);
   if (received && File.Exists(path)) {
    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(receivedDirectory));
    string full = Path.GetFullPath(path);
    string dir = Path.GetDirectoryName(full);
    if ((!string.Equals(dir, root, StringComparison.OrdinalIgnoreCase) &&
         !string.Equals(Path.GetDirectoryName(dir), root, StringComparison.OrdinalIgnoreCase)) ||
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
        (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0 ||
        (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
     throw new IOException("仅可删除接收文件夹中的普通文件。");
    if (!confirm(full)) return false;
    File.Delete(full);
   }
   if (record != null) TransferJournal.Remove(record);
   return true;
  }

  internal static string[] RecentFiles(int max) {
   try {
    if (!Directory.Exists(receivedDirectory) || max <= 0) return Array.Empty<string>();
    // Received files are archived into a yyyy-MM-dd subfolder, so scan recursively.
    var files = Directory.GetFiles(receivedDirectory, "*", new EnumerationOptions {
     RecurseSubdirectories = true, MaxRecursionDepth = 1,
     AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
    });
     // A ".part" file is an unfinished transfer, not something the user received.
     var finished = new List<string>(files.Length);
     foreach (var file in files) {
      if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) finished.Add(file);
     }
     files = finished.ToArray();
    Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
    if (files.Length > max) Array.Resize(ref files, max);
    return files;
   } catch (Exception) { return Array.Empty<string>(); }
  }

  internal static void Trace(string message) {
   // Same file as the per-file "desktop transfer result" lines, so one log explains one transfer.
   TransferJournal.AppendLog(message);
  }

  internal static void OpenReceivedFolder() {
   try {
    Directory.CreateDirectory(receivedDirectory);
    Process.Start(new ProcessStartInfo { FileName = receivedDirectory, UseShellExecute = true });
   } catch (Exception) { }
  }
 }
}
