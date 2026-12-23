// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Penguin.ClipboardSync {
 internal static class DesktopTransferNotifications {
  const string AppId = "Penguin.ClipboardSync";
  const string Group = "LocalSend";
  static readonly ConcurrentDictionary<string, long> LastUpdate = new();
  static readonly Lazy<ToastNotifier> Notifier = new(CreateNotifier);

  static ToastNotifier CreateNotifier() {
   using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
   key?.SetValue("DisplayName", "Seesea");
   return ToastNotificationManager.CreateToastNotifier(AppId);
  }

  internal static void Update(string id, bool sending, double? fraction, bool? success = null) {
   if (LocalSendRuntime.IsLoopback) return;
   try {
    string tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).Substring(0, 16);
    long now = Environment.TickCount64;
    bool first = LastUpdate.TryAdd(tag, now);
    if (!first && success == null && fraction != 1 &&
        LastUpdate.TryGetValue(tag, out long last) && now - last < 250) return;
    LastUpdate[tag] = now;
    var data = new NotificationData();
    data.Values["status"] = success switch {
     true => sending ? "发送完成" : "接收完成",
     false => "传输失败",
     null => sending ? "正在发送" : "正在接收"
    };
    data.Values["value"] = fraction.HasValue
        ? Math.Clamp(fraction.Value, 0, 1).ToString("0.000", CultureInfo.InvariantCulture)
        : "indeterminate";
    data.Values["valueText"] = fraction.HasValue
        ? Math.Clamp(fraction.Value, 0, 1).ToString("P0", CultureInfo.InvariantCulture) : "";
    try {
     var notifier = Notifier.Value;
     if (!first && notifier.Update(data, tag, Group) == NotificationUpdateResult.Succeeded) return;
     if (!first && success == null) return;
     var doc = new XmlDocument();
     doc.LoadXml("<toast><visual><binding template='ToastGeneric'><text>Seesea</text>" +
       "<progress value='{value}' valueStringOverride='{valueText}' status='{status}'/>" +
       "</binding></visual></toast>");
     notifier.Show(new ToastNotification(doc) {
      Tag = tag, Group = Group, Data = data, ExpirationTime = DateTimeOffset.Now.AddMinutes(20)
     });
    } finally {
     if (success != null) LastUpdate.TryRemove(tag, out _);
    }
   } catch (Exception error) {
    System.Diagnostics.Debug.WriteLine("LocalSend notification: " + error.Message);
   }
  }
 }
}
