// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Penguin.ClipboardSync {
 internal sealed class HotspotPhoneStore {
  static readonly byte[] Purpose = Encoding.ASCII.GetBytes("penguin-hotspot-phone-v1");
  readonly string path;

  internal sealed class Record {
   internal readonly string Name;
   internal readonly string Fingerprint;
   internal readonly byte[] Key;

   internal Record(string name, string fingerprint, byte[] key) {
    Name = name;
    Fingerprint = fingerprint;
    Key = key;
   }
  }

  internal HotspotPhoneStore(string stateDirectory) {
   path = Path.Combine(stateDirectory, "hotspot-phone");
  }

  internal Record Read() {
   byte[] protectedBytes;
   try { protectedBytes = File.ReadAllBytes(path); }
   catch (FileNotFoundException) { return null; }
   catch (DirectoryNotFoundException) { return null; }
   if (protectedBytes.Length > 4096) throw new InvalidDataException("Invalid hotspot record size");
   byte[] clear = ProtectedData.Unprotect(protectedBytes, Purpose, DataProtectionScope.CurrentUser);
   try {
    using var stream = new MemoryStream(clear, false);
    using var reader = new BinaryReader(stream, Encoding.UTF8);
    string name = reader.ReadString();
    string fingerprint = reader.ReadString();
    byte[] key = reader.ReadBytes(32);
    if (name.Length > 120 || fingerprint.Length != 64 || key.Length != 32 || stream.Position != stream.Length) {
     CryptographicOperations.ZeroMemory(key);
     throw new InvalidDataException("Invalid hotspot record");
    }
    return new Record(name, fingerprint, key);
   } finally {
    CryptographicOperations.ZeroMemory(clear);
   }
  }

  internal void Save(string name, string fingerprint, byte[] key) {
   if (fingerprint.Length != 64 || Convert.FromHexString(fingerprint).Length != 32 || key.Length != 32)
    throw new ArgumentException("Invalid hotspot device identity");
   var current = Read();
   if (current != null) {
    CryptographicOperations.ZeroMemory(current.Key);
    if (!string.Equals(current.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
     throw new InvalidOperationException("请先解除已配对的手机");
   }

   using var buffer = new MemoryStream();
   byte[] encrypted;
   try {
    using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
    string label = string.IsNullOrWhiteSpace(name) ? "手机" : name[..Math.Min(name.Length, 120)];
    writer.Write(label);
    writer.Write(fingerprint.ToLowerInvariant());
    writer.Write(key);
    writer.Flush();
    byte[] clear = buffer.ToArray();
    try { encrypted = ProtectedData.Protect(clear, Purpose, DataProtectionScope.CurrentUser); }
    finally { CryptographicOperations.ZeroMemory(clear); }
   } finally {
    CryptographicOperations.ZeroMemory(buffer.GetBuffer());
   }

   string directory = Path.GetDirectoryName(path);
   Directory.CreateDirectory(directory);
   string temporary = Path.Combine(directory, "hotspot-" + Guid.NewGuid().ToString("N") + ".tmp");
   try {
    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
     stream.Write(encrypted);
     stream.Flush(true);
    }
    File.Move(temporary, path, overwrite: true);
   } finally {
    File.Delete(temporary);
   }
  }

  internal void Forget() => File.Delete(path);
 }
}
