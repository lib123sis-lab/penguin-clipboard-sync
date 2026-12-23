// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Diagnostics;
using System.IO;

namespace Penguin.ClipboardSync {
 // Turns "the file a notification points at" into an explorer.exe argument list.
 // Kept pure (no filesystem writes, injectable probes) so the fallback order can be self-checked.
 internal static class ExplorerTarget {
  internal static string BuildArguments(string filePath, string receivedDirectory) {
   return BuildArguments(filePath, receivedDirectory, File.Exists, Directory.Exists);
  }

  internal static string BuildArguments(string filePath, string receivedDirectory, Func<string, bool> fileExists, Func<string, bool> directoryExists) {
   string file = FullPathOrNull(filePath);
   if (file != null && fileExists(file)) return "/select," + Quote(file);

   string parent = null;
   if (file != null) {
    try { parent = Path.GetDirectoryName(file); } catch (Exception) { }
   }
   if (!string.IsNullOrEmpty(parent) && directoryExists(parent)) return Quote(parent);

   string root = FullPathOrNull(receivedDirectory);
   return root == null ? null : Quote(root);
  }

  // A notification is not permission to run a received executable, shortcut or
  // script. Only preview normal local photos and plain text inside the inbox.
  internal static bool CanPreview(string path, string directory) {
   try {
    string file = FullPathOrNull(path), root = FullPathOrNull(directory);
    if (file == null || root == null || !Path.IsPathFullyQualified(path) ||
        !string.Equals(Path.GetDirectoryName(file), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase) ||
        file.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFileName(file).Contains(':') ||
        !File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
    return Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp"
        or ".gif" or ".bmp" or ".heic" or ".txt";
   } catch (Exception) { return false; }
  }

  internal static void OpenNotification(string path, string directory) {
   if (CanPreview(path, directory)) {
    try {
     using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
     return;
    } catch (Exception) { }
   }
   Open(path, directory);
  }

  internal static void Open(string filePath, string receivedDirectory) {
   try {
    string arguments = BuildArguments(filePath, receivedDirectory);
    if (arguments == null) return;
    string root = FullPathOrNull(receivedDirectory);
    if (root != null) Directory.CreateDirectory(root);
    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = arguments, UseShellExecute = true });
   } catch (Exception) { }
  }

  static string Quote(string path) { return "\"" + path + "\""; }

  static string FullPathOrNull(string value) {
   try {
    if (string.IsNullOrWhiteSpace(value)) return null;
    return Path.GetFullPath(value);
   } catch (Exception) { return null; }
  }
 }
}
