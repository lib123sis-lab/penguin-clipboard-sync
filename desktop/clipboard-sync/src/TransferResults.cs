// SPDX-License-Identifier: LGPL-2.1-or-later
// W-05: per-file transfer results (success / failure / cancel), retry bookkeeping and SHA-256.
//
// LocalSend.cs only knows "a file arrived" or "it did not". The「最近传输」list needs one row per
// file with bytes, duration, failure reason, the local hash and the retry attempt count, so that
// lives here instead of inside the protocol code. Everything is process-local: the list is the
// in-memory journal plus whatever is already on disk (see LocalSendRuntime.RecentFiles).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Penguin.ClipboardSync {
 /// <summary>Lifecycle of one file: received, failed, cancelled, or waiting for the sender to resend.</summary>
 internal enum TransferStatus { Success, Failed, Cancelled, Waiting }

 internal enum TransferDirection { Inbound, Outbound }

 /// <summary>Outcome of a single file as produced by the receiving side of the protocol.</summary>
 internal enum FileOutcomeStatus { Success, Failed, Cancelled }

 /// <summary>One received file, produced by <c>LocalSendService.Upload</c> once the transfer ended.</summary>
 internal sealed class FileOutcome {
  internal string FileName = "file";
  internal string Path = "";
  internal long Bytes;
  internal long DurationMs;
  internal FileOutcomeStatus Status = FileOutcomeStatus.Success;
  internal string Reason = "";
  internal string LocalSha256 = "";
  internal string PeerSha256 = "";
  internal string PeerAlias = "";
 }

 /// <summary>One row in「最近传输」, also the shape written to the transfer log.</summary>
 internal sealed class TransferResult {
  internal string Id = Guid.NewGuid().ToString("N");
  internal TransferDirection Direction;
  internal TransferStatus Status;
  internal string FileName = "file";
  internal string Path = "";
  internal long Bytes;
  internal long DurationMs;
  internal string Reason = "";
  internal string LocalSha256 = "";
  internal string PeerSha256 = "";
  internal string HashNote = "";
  internal int Attempt = 1;
  internal string PeerAlias = "";
  internal DateTime When = DateTime.Now;
  /// <summary>Set for outbound rows so「重试」can resend exactly the file that failed.</summary>
  internal string RetryPath = "";
  internal LocalSendDevice Peer;

  /// <summary>Only failed rows are retryable; successes must never be sent again.</summary>
  internal bool Retryable => Status == TransferStatus.Failed;

  internal string StatusText {
   get {
    switch (Status) {
     case TransferStatus.Success: return Attempt > 1 ? "成功（第 " + Attempt.ToString(CultureInfo.InvariantCulture) + " 次）" : "成功";
     case TransferStatus.Failed: return Attempt > 1 ? "失败（第 " + Attempt.ToString(CultureInfo.InvariantCulture) + " 次）" : "失败";
     case TransferStatus.Cancelled: return "已取消";
     default: return "等待重发（第 " + (Attempt + 1).ToString(CultureInfo.InvariantCulture) + " 次）";
    }
   }
  }

  internal string ShortHash => LocalSha256.Length == 0 ? "—" : FileDigest.Short(LocalSha256);
  internal string SizeText => FileDigest.FormatBytes(Bytes);
  internal string DurationText => DurationMs >= 1000
      ? (DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s"
      : DurationMs.ToString(CultureInfo.InvariantCulture) + "ms";

  /// <summary>One line for the list box: status, name, size, duration and the truncated hash.</summary>
  internal string Describe() {
   var builder = new StringBuilder();
   builder.Append(StatusText).Append("  ").Append(FileName)
     .Append("  ·  ").Append(SizeText)
     .Append("  ·  ").Append(DurationText)
     .Append("  ·  SHA ").Append(ShortHash);
   if (Status == TransferStatus.Failed && Reason.Length > 0) builder.Append("  ·  ").Append(OneLine(Reason, 120));
   else if (Status == TransferStatus.Waiting) builder.Append("  ·  ").Append(OneLine(Reason, 120));
   return builder.ToString();
  }

  /// <summary>Copy the outcome of a retry attempt onto this row, keeping the attempt count.</summary>
  internal void Adopt(TransferResult fresh) {
   if (fresh == null) return;
   Status = fresh.Status;
   Bytes = fresh.Bytes;
   DurationMs = fresh.DurationMs;
   Reason = fresh.Reason ?? "";
   LocalSha256 = fresh.LocalSha256 ?? "";
   PeerSha256 = fresh.PeerSha256 ?? "";
   HashNote = fresh.HashNote ?? "";
   if (!string.IsNullOrEmpty(fresh.Path)) Path = fresh.Path;
   When = DateTime.Now;
  }

  internal static string OneLine(string text, int max) {
   if (string.IsNullOrEmpty(text)) return "";
   var builder = new StringBuilder(text.Length);
   foreach (char ch in text) builder.Append(ch == '\r' || ch == '\n' || ch == '\t' ? ' ' : ch);
   string flat = builder.ToString().Trim();
   if (flat.Length <= max) return flat;
   return flat.Substring(0, max) + "…";
  }
 }

 /// <summary>Counts behind the「传输汇总」line; one file belongs to exactly one status bucket.</summary>
 internal sealed class TransferSummary {
  internal int Total;
  internal int Success;
  internal int Failed;
  internal int Cancelled;
  internal int Waiting;
  internal long Bytes;

  /// <summary>Only failures are offered for retry; successes and cancellations are never resent.</summary>
  internal int Retryable => Failed;

  internal static TransferSummary From(IEnumerable<TransferResult> rows) {
   var summary = new TransferSummary();
   if (rows == null) return summary;
   foreach (var row in rows) {
    if (row == null) continue;
    summary.Total++;
    summary.Bytes += row.Bytes;
    switch (row.Status) {
     case TransferStatus.Success: summary.Success++; break;
     case TransferStatus.Failed: summary.Failed++; break;
     case TransferStatus.Cancelled: summary.Cancelled++; break;
     default: summary.Waiting++; break;
    }
   }
   return summary;
  }

  /// <summary>
  /// One line for the「最近传输」card. The count/byte layout matches the Android summary
  /// (`i18n_link_transfer_summary`) so both senders report the same batch in the same shape.
  /// </summary>
  internal string Describe() {
   if (Total == 0) return "传输汇总：暂无逐文件结果。";
   var builder = new StringBuilder();
   builder.Append("传输汇总：成功 ").Append(Success)
     .Append(" · 失败 ").Append(Failed)
     .Append(" · 取消 ").Append(Cancelled);
   if (Waiting > 0) builder.Append(" · 等待重发 ").Append(Waiting);
   builder.Append("，共 ").Append(Total).Append(" 个文件 / ").Append(FileDigest.FormatBytes(Bytes));
   return builder.ToString();
  }

  /// <summary>Machine-readable companion line; one per outbound batch.</summary>
  internal string LogLine(string direction) {
   var builder = new StringBuilder();
   builder.Append("desktop transfer summary")
     .Append(" total=").Append(Total.ToString(CultureInfo.InvariantCulture))
     .Append(" success=").Append(Success.ToString(CultureInfo.InvariantCulture))
     .Append(" failed=").Append(Failed.ToString(CultureInfo.InvariantCulture))
     .Append(" cancelled=").Append(Cancelled.ToString(CultureInfo.InvariantCulture))
     .Append(" waiting=").Append(Waiting.ToString(CultureInfo.InvariantCulture))
     .Append(" bytes=").Append(Bytes.ToString(CultureInfo.InvariantCulture))
     .Append(" retryable=").Append(Retryable.ToString(CultureInfo.InvariantCulture))
     .Append(" dir=").Append(string.IsNullOrEmpty(direction) ? "-" : direction);
   return builder.ToString();
  }
 }

 /// <summary>Streaming SHA-256 helpers, shared by the receiver and the sender.</summary>
 internal static class FileDigest {
  /// <summary>SHA-256 of a file as lowercase hex; the stream is read in chunks, never loaded whole.</summary>
  internal static string HashFile(string path) {
   using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
   using var sha = SHA256.Create();
   return ToHex(sha.ComputeHash(stream));
  }

  internal static string TryHashFile(string path, System.Threading.CancellationToken lifetime = default, Func<bool> cancelled = null) {
   try {
    if (string.IsNullOrEmpty(path)) return "";
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var pool = System.Buffers.ArrayPool<byte>.Shared;
    var block = pool.Rent(stream.Length >= 1048576 ? 524288 : 65536);
    try {
     while (true) {
      lifetime.ThrowIfCancellationRequested();
      if (cancelled?.Invoke() == true) throw new OperationCanceledException();
      int n = stream.Read(block, 0, block.Length);
      if (n == 0) return ToHex(hash.GetHashAndReset());
      hash.AppendData(block, 0, n);
     }
    } finally {
     pool.Return(block, clearArray: true);
    }
   } catch (OperationCanceledException) {
    throw;
   } catch (Exception) {
    return "";
   }
  }

  internal static string ToHex(byte[] bytes) => bytes == null || bytes.Length == 0 ? "" : Convert.ToHexString(bytes).ToLowerInvariant();

  /// <summary>Normalise a hash that came over the wire ("AA:BB:…" or upper case) to lowercase hex.</summary>
  internal static string Normalize(string hash) {
   if (string.IsNullOrEmpty(hash)) return "";
   var builder = new StringBuilder(hash.Length);
   foreach (char ch in hash) {
    if (ch == ':' || ch == '-' || ch == ' ' || ch == '"') continue;
    builder.Append(char.ToLowerInvariant(ch));
   }
   string flat = builder.ToString();
   if (flat.Length != 64) return "";
   foreach (char ch in flat) if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return "";
   return flat;
  }

  internal static string Short(string hash, int length = 12) {
   if (string.IsNullOrEmpty(hash)) return "—";
   return hash.Length <= length ? hash : hash.Substring(0, length);
  }

  internal static string FormatBytes(long bytes) {
   if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
   double value = bytes;
   string[] units = { "KB", "MB", "GB", "TB" };
   int unit = -1;
   do {
    value /= 1024;
    unit++;
   } while (value >= 1024 && unit < units.Length - 1);
   return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
  }
 }

 /// <summary>Process-local list of transfer results plus the shared transfer log.</summary>
 internal static class TransferJournal {
  internal const int MaxEntries = 80;
  internal const string LogFileName = "penguin-localsend.log";
  static readonly object gate = new object();
  static readonly List<TransferResult> entries = new List<TransferResult>();

  /// <summary>Same file LocalSendRuntime.Trace writes, so one log tells the whole story.</summary>
  internal static string LogPath => Path.Combine(Path.GetTempPath(), LogFileName);

  internal static void AppendLog(string message) {
   if (string.IsNullOrEmpty(message)) return;
   try {
    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + message + Environment.NewLine);
   } catch (Exception) { }
  }

  /// <summary>Per-status totals for the「传输汇总」line; history files without a result are not counted.</summary>
  internal static TransferSummary Summarize(IEnumerable<TransferResult> rows) => TransferSummary.From(rows);

  /// <summary>
  /// Directory for copies of failed transient files (clipboard images / text files live under
  /// %TEMP% and would otherwise be deleted by their sender before「重试」can read them again).
  /// Android keeps the same copy under files/localsend/retry/&lt;entry&gt;.
  /// </summary>
  internal static string RetryRoot { get; private set; } = "";
  static bool retryRootPrepared;

  internal static void PrepareRetryRoot(string root) {
   if (string.IsNullOrEmpty(root)) return;
   if (retryRootPrepared && string.Equals(RetryRoot, root, StringComparison.OrdinalIgnoreCase)) return;
   RetryRoot = root;
   retryRootPrepared = true;
   try {
    if (Directory.Exists(root)) Directory.Delete(root, true);
    Directory.CreateDirectory(root);
   } catch (Exception) { }
  }

  /// <summary>Copy a failed transient file aside so the retry can still read it after the sender's finally block.</summary>
  internal static void RetainOutboundCopy(TransferResult row) {
   if (row == null || row.Direction != TransferDirection.Outbound || row.Status != TransferStatus.Failed) return;
   string source = row.RetryPath;
   if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(RetryRoot) || !File.Exists(source)) return;
   if (!IsTransientPath(source)) return;
   try {
    string directory = Path.Combine(RetryRoot, row.Id);
    Directory.CreateDirectory(directory);
    string target = Path.Combine(directory, Path.GetFileName(source));
    File.Copy(source, target, true);
    if (File.Exists(target) && new FileInfo(target).Length == new FileInfo(source).Length) row.RetryPath = target;
   } catch (Exception) { }
  }

  /// <summary>Success or eviction removes the retained copy; failures keep it for the next retry.</summary>
  internal static void DropRetryCopy(TransferResult row) {
   if (row == null || string.IsNullOrEmpty(row.RetryPath) || string.IsNullOrEmpty(RetryRoot)) return;
   try {
    string full = Path.GetFullPath(row.RetryPath);
    string root = Path.GetFullPath(RetryRoot);
    if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
    string directory = Path.GetDirectoryName(full);
    if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory)) Directory.Delete(directory, true);
   } catch (Exception) { }
  }

  static bool IsTransientPath(string path) {
   try {
    string temp = Path.GetFullPath(Path.GetTempPath());
    string full = Path.GetFullPath(path);
    return full.StartsWith(temp, StringComparison.OrdinalIgnoreCase);
   } catch (Exception) {
    return false;
   }
  }

  /// <summary>Newest first, capped — the UI polls this on every tick.</summary>
  internal static IReadOnlyList<TransferResult> Snapshot(int max = MaxEntries) {
   var copy = new List<TransferResult>();
   lock (gate) {
    int limit = max <= 0 || max > entries.Count ? entries.Count : max;
    for (int i = 0; i < limit; i++) copy.Add(entries[i]);
   }
   return copy;
  }

  internal static void Remove(TransferResult entry) {
   lock (gate) {
    if (entries.Remove(entry)) DropRetryCopy(entry);
   }
  }

  internal static TransferResult Record(TransferResult entry) {
   if (entry == null) return null;
   lock (gate) {
    entries.Insert(0, entry);
    Trim();
   }
   AppendLog(TransferResult.OneLine(LogLine(entry), 2000));
   return entry;
  }

  /// <summary>
  /// Record one received file. If the user asked to retry an inbound failure, the pending row is
  /// reused so the attempt count and the retry intent stay on the same line.
  /// </summary>
  internal static TransferResult RecordInbound(FileOutcome outcome) {
   if (outcome == null) return null;
   TransferResult waiting = null;
   lock (gate) {
    for (int i = 0; i < entries.Count; i++) {
     var candidate = entries[i];
     if (candidate.Direction == TransferDirection.Inbound && candidate.Status == TransferStatus.Waiting &&
         string.Equals(candidate.FileName, outcome.FileName, StringComparison.OrdinalIgnoreCase)) {
      waiting = candidate;
      break;
     }
    }
   }
   if (waiting != null) {
    lock (gate) {
     waiting.Attempt = waiting.Attempt + 1;
     ApplyInbound(waiting, outcome);
    }
    AppendLog(LogLine(waiting));
    return waiting;
   }
   var fresh = new TransferResult { Direction = TransferDirection.Inbound };
   ApplyInbound(fresh, outcome);
   return Record(fresh);
  }

  static void ApplyInbound(TransferResult row, FileOutcome outcome) {
   row.FileName = string.IsNullOrEmpty(outcome.FileName) ? row.FileName : outcome.FileName;
   row.Path = outcome.Path ?? "";
   row.Bytes = outcome.Bytes;
   row.DurationMs = outcome.DurationMs;
   row.Status = Map(outcome.Status);
   row.Reason = outcome.Reason ?? "";
   row.LocalSha256 = outcome.LocalSha256 ?? "";
   row.PeerSha256 = outcome.PeerSha256 ?? "";
   row.HashNote = HashNote(row.LocalSha256, row.PeerSha256);
   row.PeerAlias = outcome.PeerAlias ?? "";
   row.When = DateTime.Now;
  }

  /// <summary>Arm an inbound failure: wait for the phone to send the same file again.</summary>
  internal static bool ArmInboundRetry(TransferResult row) {
   if (row == null || row.Direction != TransferDirection.Inbound || row.Status != TransferStatus.Failed) return false;
   lock (gate) {
    row.Status = TransferStatus.Waiting;
    row.Reason = "等待手机重新发送该文件（接收端不能主动拉取）。";
   }
   AppendLog(LogLine(row) + " code=waiting-for-resend");
   return true;
  }

  /// <summary>Mark a retry that could not even start (missing source file, vanished device…).</summary>
  internal static void FailRetry(TransferResult row, string reason) {
   if (row == null) return;
   lock (gate) {
    row.Status = TransferStatus.Failed;
    row.Reason = string.IsNullOrEmpty(reason) ? "重试失败。" : reason;
    row.When = DateTime.Now;
   }
   AppendLog(LogLine(row));
  }

  /// <summary>Fold the result of a retry attempt into the row the user clicked.</summary>
  internal static TransferResult ApplyRetry(TransferResult row, TransferResult fresh) {
   if (row == null) return null;
   lock (gate) {
    row.Attempt = row.Attempt + 1;
    if (fresh == null) {
     row.Status = TransferStatus.Failed;
     row.Reason = "重试失败：没有拿到逐文件结果。";
     row.When = DateTime.Now;
    } else {
     row.Adopt(fresh);
    }
   }
   if (row.Status == TransferStatus.Success) DropRetryCopy(row);
   AppendLog(LogLine(row));
   return row;
  }

  internal static TransferStatus Map(FileOutcomeStatus status) {
   switch (status) {
    case FileOutcomeStatus.Success: return TransferStatus.Success;
    case FileOutcomeStatus.Cancelled: return TransferStatus.Cancelled;
    default: return TransferStatus.Failed;
   }
  }

  internal static string HashNote(string local, string peer) {
   if (string.IsNullOrEmpty(local)) return "未能计算本机哈希。";
   if (string.IsNullOrEmpty(peer)) return "发送端未提供哈希，仅记录本机哈希。";
   return string.Equals(local, peer, StringComparison.OrdinalIgnoreCase) ? "两端 SHA-256 一致。" : "哈希不一致。";
  }

  static string StatusWord(TransferStatus status) {
   switch (status) {
    case TransferStatus.Success: return "成功";
    case TransferStatus.Failed: return "失败";
    case TransferStatus.Cancelled: return "已取消";
    default: return "等待重发";
   }
  }

  static string StatusCode(TransferStatus status) {
   switch (status) {
    case TransferStatus.Success: return "success";
    case TransferStatus.Failed: return "failed";
    case TransferStatus.Cancelled: return "cancelled";
    default: return "waiting";
   }
  }

  /// <summary>The log contract: desktop transfer result name=… status=… bytes=… reason=… .</summary>
  internal static string LogLine(TransferResult row) {
   if (row == null) return "";
   var builder = new StringBuilder();
   builder.Append("desktop transfer result")
     .Append(" name=").Append(TransferResult.OneLine(row.FileName, 200))
     .Append(" status=").Append(StatusWord(row.Status))
     .Append(" bytes=").Append(row.Bytes.ToString(CultureInfo.InvariantCulture))
     .Append(" reason=").Append(row.Reason.Length == 0 ? "-" : TransferResult.OneLine(row.Reason, 200))
     .Append(" dir=").Append(row.Direction == TransferDirection.Inbound ? "in" : "out")
     .Append(" attempt=").Append(row.Attempt.ToString(CultureInfo.InvariantCulture))
     .Append(" ms=").Append(row.DurationMs.ToString(CultureInfo.InvariantCulture))
     .Append(" sha256=").Append(row.LocalSha256.Length == 0 ? "-" : row.LocalSha256)
     .Append(" peer_sha256=").Append(row.PeerSha256.Length == 0 ? "-" : row.PeerSha256)
     .Append(" peer=").Append(row.PeerAlias.Length == 0 ? "-" : TransferResult.OneLine(row.PeerAlias, 80))
     .Append(" code=").Append(StatusCode(row.Status));
   return builder.ToString();
  }

  /// <summary>Keep the list bounded but keep failures around so「重试」still has something to click.</summary>
  static void Trim() {
   while (entries.Count > MaxEntries) {
    int victim = -1;
    for (int i = entries.Count - 1; i >= 0; i--) {
     if (entries[i].Status != TransferStatus.Failed) { victim = i; break; }
    }
    if (victim < 0) victim = entries.Count - 1;
    DropRetryCopy(entries[victim]);
    entries.RemoveAt(victim);
   }
  }
 }
}
