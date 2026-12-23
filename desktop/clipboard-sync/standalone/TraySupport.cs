// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Penguin.ClipboardSync {
 // Resident tray icon: the window can be closed without stopping the LocalSend endpoint.
 internal sealed class TraySupport : IDisposable {
  readonly ClientForm form;
  readonly DesktopSettings settings;
  readonly NotifyIcon icon;
  readonly SynchronizationContext ui;
  readonly ToolStripMenuItem localSendItem = new ToolStripMenuItem("附近设备") { Name = "trayLocalSend" };
  readonly ToolStripMenuItem sendItem = new ToolStripMenuItem("选择设备发送") { Name = "traySendClipboard" };
  readonly ToolStripMenuItem openItem = new ToolStripMenuItem("打开窗口") { Name = "trayOpen" };
  readonly ToolStripMenuItem closeToTrayItem = new ToolStripMenuItem("关闭窗口时最小化到托盘") { Name = "trayCloseToTray", CheckOnClick = true };
  readonly ToolStripMenuItem pauseItem = new ToolStripMenuItem("关闭多端互联") { Name = "trayPause" };
  string pendingReceivedFile = "";
  bool disposed;

  internal TraySupport(ClientForm form, DesktopSettings settings) {
   this.form = form;
   this.settings = settings;
   ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

   var menu = new ContextMenuStrip { ShowImageMargin = false };
   openItem.Font = new Font(openItem.Font, FontStyle.Bold);
   openItem.Click += (s, e) => form.ShowRequest();
   sendItem.Click += (s, e) => form.TraySendClipboard();
   closeToTrayItem.Checked = settings.CloseToTray;
   closeToTrayItem.CheckedChanged += (s, e) => { settings.CloseToTray = closeToTrayItem.Checked; settings.Save(); };

   var openFolder = new ToolStripMenuItem("打开接收文件夹");
   openFolder.Click += (s, e) => LocalSendRuntime.OpenReceivedFolder();
   localSendItem.DropDownItems.Add(openFolder);
   localSendItem.DropDownItems.Add(new ToolStripSeparator());
   localSendItem.DropDownOpening += (s, e) => RefreshLocalSend();

   var exitItem = new ToolStripMenuItem("退出");
   exitItem.Click += (s, e) => form.ExitApplication();

   pauseItem.Click += (s, e) => form.TogglePause(settings.NearbyEnabled);
   menu.Opening += (s, e) => UpdateConnection();

   menu.Items.AddRange(new ToolStripItem[] {
    openItem, sendItem, localSendItem, new ToolStripSeparator(), pauseItem, closeToTrayItem, new ToolStripSeparator(), exitItem
   });

   icon = new NotifyIcon {
    Icon = AppIcon(),
    Text = "Seesea "+Application.ProductVersion,
    Visible = true,
    ContextMenuStrip = menu
   };
   icon.DoubleClick += (s, e) => form.ShowRequest();
   icon.BalloonTipClicked += (s, e) => {
    if (form.HasPendingRequest) form.ShowRequest();
    else if (!string.IsNullOrEmpty(pendingReceivedFile)) OpenPendingReceivedFile();
    else form.ShowFromTray();
   };
   LocalSendRuntime.PeersChanged += RefreshSoon;
  }

  internal void UpdateConnection() {
   pauseItem.Text = settings.NearbyEnabled ? "关闭多端互联" : "开启多端互联";
   sendItem.Enabled = LocalSendRuntime.Running;
   bool waiting = settings.NearbyEnabled && form.HasPendingRequest;
   openItem.Text = waiting ? "查看待确认的接收请求" : "打开窗口";
   string state = !settings.NearbyEnabled ? "已关闭" : waiting ? " · 等待接收确认" :
       LocalSendRuntime.Running ? "已开启" : "等待连接";
   icon.Text = "Seesea " + Application.ProductVersion + " · 多端互联" + state;
  }

  static Icon AppIcon() {
   try {
    string path = Environment.ProcessPath;
    if (!string.IsNullOrEmpty(path)) {
     var extracted = Icon.ExtractAssociatedIcon(path);
     if (extracted != null) return extracted;
    }
   } catch (Exception) { }
   return PenguinArt.CreateIcon(32);
  }

  internal void RefreshSoon() {
   try { ui.Post(_ => RefreshLocalSend(), null); } catch (Exception) { }
  }

  internal void RefreshLocalSend() {
   if (disposed) return;
   while (localSendItem.DropDownItems.Count > 1) localSendItem.DropDownItems.RemoveAt(1);
   var peers = LocalSendRuntime.Peers;
   bool any = false;
   foreach (var peer in peers) {
    if (string.IsNullOrEmpty(peer.Host)) continue;
    any = true;
    string alias = peer.Alias;
    var item = new ToolStripMenuItem(alias + " · " + peer.Host);
    var device = peer;
    var sendClip = new ToolStripMenuItem("发送剪贴板");
    sendClip.Click += (s, e) => SendClipboard(device);
    var sendFile = new ToolStripMenuItem("发送文件…");
    sendFile.Click += (s, e) => SendFile(device);
    item.DropDownItems.Add(sendClip);
    item.DropDownItems.Add(sendFile);
    localSendItem.DropDownItems.Add(item);
   }
   if (!any) {
    var empty = new ToolStripMenuItem(LocalSendRuntime.Paused ? "多端互联已关闭" : "未发现设备") { Enabled = false };
    localSendItem.DropDownItems.Add(empty);
   }
  }

  void SendClipboard(LocalSendDevice peer) {
   var send = LocalSendRuntime.CaptureClipboardSend();
   if (send == null) { ShowBalloon("LocalSend", "剪贴板为空，没有可发送的内容"); return; }
   string alias = peer.Alias;
   new Thread(() => {
    bool ok = send(peer);
    ShowBalloon("LocalSend", ok ? "已发送剪贴板到 " + alias : "发送剪贴板失败");
   }) { IsBackground = true }.Start();
  }

  void SendFile(LocalSendDevice peer) {
   var lifetime = LocalSendRuntime.Lifetime;
   using var dialog = new OpenFileDialog { Title = "发送文件到 " + peer.Alias, Multiselect = true, CheckFileExists = true };
   if (dialog.ShowDialog(form) != DialogResult.OK) return;
   var files = dialog.FileNames;
   string alias = peer.Alias;
   new Thread(() => {
    var result = LocalSendRuntime.SendFiles(peer, files, null, null, lifetime);
    if (result.Cancelled) return;
    if (result.FailureDetails.Count == 0) ShowBalloon("LocalSend", "已发送 " + result.Sent + " 个文件到 " + alias);
    else ui.Post(_ => { if (!disposed) form.ShowFileSendResult(result, alias); }, null);
   }) { IsBackground = true }.Start();
  }

  internal void ShowFileReceivedBalloon(string path) {
   var action = ExplorerTarget.CanPreview(path, LocalSendRuntime.ReceivedDirectory) ? "点击打开文件" : "点击定位到文件";
   ShowBalloon("已接收文件", ClientForm.ShortFileName(Path.GetFileName(path), 72) + "\n" + action, path);
  }

  /// <summary>W-05: a failed file must never be silent — tray hint plus the red row in「最近传输」.</summary>
  internal void ShowTransferFailedBalloon(string fileName, string reason) {
   if (disposed) return;
   string name = string.IsNullOrEmpty(fileName) ? "文件" : fileName;
   ShowBalloon("文件接收失败", string.IsNullOrEmpty(reason) ? name : name + "\n" + reason);
  }

  void OpenPendingReceivedFile() {
   string path = pendingReceivedFile;
   if (string.IsNullOrEmpty(path)) return;
   pendingReceivedFile = "";
   ExplorerTarget.OpenNotification(path, LocalSendRuntime.ReceivedDirectory);
  }

  internal void ShowBalloon(string title, string text, string file = null) {
   if (disposed) return;
   try {
    ui.Post(_ => {
     if (disposed) return;
     // Associate the path on the UI thread with this balloon. Unrelated notifications
     // must never reopen a previous transfer.
     pendingReceivedFile = file ?? "";
     try { icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info); }
     catch (Exception) { pendingReceivedFile = ""; }
    }, null);
   } catch (Exception) { }
  }

  public void Dispose() {
   if (disposed) return;
   disposed = true;
   LocalSendRuntime.PeersChanged -= RefreshSoon;
   try { icon.Visible = false; icon.Dispose(); } catch (Exception) { }
  }
 }
}
