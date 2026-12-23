// SPDX-License-Identifier: LGPL-2.1-or-later
// Single-screen desktop client. Everything here rides on LocalSend: discovery, clipboard text,
// file transfers.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Penguin.ClipboardSync {
 public sealed partial class ClientForm : Form {
  readonly string stateDirectory;
  string deviceName;
  readonly DesktopSettings settings;
  readonly TraySupport tray;
  readonly Label sendFeedback = new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
  readonly List<ClipEntry> history = new();
  readonly System.Windows.Forms.Timer clock = new() {Interval=500};
  readonly Bitmap standing;
  bool closingForExit;
  int takingRequest;
  LocalSendService.Offer pending;
  TaskCompletionSource<bool> decision;
  long deadline;
  LocalSendDevice recipient;
  string draft="";
  readonly List<string> picked = new();
  int kind, filter;
  enum Screen { Nearby, Recent, Receive, Compose, Preferences }
  Screen screen;
  public ClientForm(string stateDirectory, string name) : this(stateDirectory,name,LocalSendDevice.DefaultPort) {}
  internal ClientForm(string stateDirectory,string name,int port) {
   this.stateDirectory = Path.GetFullPath(stateDirectory);
   settings = DesktopSettings.Load(this.stateDirectory);
   deviceName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : settings.DeviceAlias ?? Environment.MachineName;
   Text = "Seesea";
   StartPosition = FormStartPosition.CenterScreen;
   Font = new Font("Microsoft YaHei UI",10F);
   AutoScaleMode = AutoScaleMode.None;
   using (var stream = typeof(ClientForm).Assembly.GetManifestResourceStream("SeeseaStanding.png"))
   using (var source = new Bitmap(stream)) standing = new Bitmap(source);
   try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? PenguinArt.CreateIcon(32); }
   catch (Exception) { Icon = PenguinArt.CreateIcon(32); }
   InitView();
   tray = new TraySupport(this,settings);
   LocalSendRuntime.ConfirmReceive = Confirm;
   LocalSendRuntime.PeersChanged += OnRuntimeChanged;
   LocalSendRuntime.StatusChanged += OnRuntimeChanged;
   LocalSendRuntime.TextReceived += OnTextReceived;
   LocalSendRuntime.FileReceived += OnFileReceived;
   LocalSendRuntime.TransferRecorded += OnTransferRecorded;
   _ = Handle;
   VisibleChanged+=(_,_)=>UpdateDiscoveryMode();
   Resize+=(_,_)=>UpdateDiscoveryMode();
   LocalSendRuntime.Start(this.stateDirectory,deviceName,port,settings.NearbyEnabled);
   System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
   tray.UpdateConnection();
   Navigate(Screen.Nearby);
   clock.Tick += (_,_) => {
    if(pending!=null) {
     int left=(int)Math.Ceiling((deadline-Environment.TickCount64)/1000d);
     if(left<=0) Decide(false);
     else if(screen==Screen.Receive) sendFeedback.Text="等待确认 · "+left+" 秒后自动拒绝";
    }
   };
   FormClosing += OnFormClosing;
   FormClosed += (_,_) => {
    System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
    decision?.TrySetResult(false);
    LocalSendRuntime.ConfirmReceive=null;
    LocalSendRuntime.PeersChanged -= OnRuntimeChanged;
    LocalSendRuntime.StatusChanged -= OnRuntimeChanged;
    LocalSendRuntime.TextReceived -= OnTextReceived;
    LocalSendRuntime.FileReceived -= OnFileReceived;
    LocalSendRuntime.TransferRecorded -= OnTransferRecorded;
    LocalSendRuntime.Stop();
    clock.Dispose(); tray.Dispose(); standing.Dispose();
    foreach(var item in history)item.Dispose();
   };
  }

  // A network worker waits for an explicit UI decision. Never block the UI thread or
  // queue an invisible second prompt while a previous request is still pending.
  internal bool HasPendingRequest => pending!=null;
  internal void ShowRequest(){
   ShowFromTray();
   if(pending!=null)Navigate(Screen.Receive);
  }
  bool Confirm(LocalSendService.Offer offer) {
   if(IsDisposed || !IsHandleCreated)return false;
   if(Interlocked.CompareExchange(ref takingRequest,1,0)!=0){offer.Refusal=409;return false;}
   var signal=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
   using var stop=offer.Lifetime.Register(()=>signal.TrySetResult(false));
   int confirmationMs=offer.ConfirmMs;
   long until=Environment.TickCount64+confirmationMs;
   try {
    BeginInvoke(new Action(()=>{
     if(IsDisposed || signal.Task.IsCompleted || Environment.TickCount64>=until)return;
     decision=signal; pending=offer; deadline=until;
     tray.UpdateConnection();
     bool notify=!Visible || WindowState==FormWindowState.Minimized || !ContainsFocus;
     ShowRequest();
     if(!LocalSendRuntime.IsLoopback) {
      // Windows may deny foreground activation to a tray process.
      if(!SystemInformation.VirtualScreen.IntersectsWith(Bounds)) CenterToScreen();
      TopMost=true;
      BringToFront();
      Activate();
     }
     clock.Start();
     if(notify && !LocalSendRuntime.IsLoopback)tray.ShowBalloon("Seesea · 有新的接收请求","请打开窗口确认接收或拒绝。");
    }));
    // Resolve expiry and a last-moment click on the *same* completion source.
    // Do not acknowledge an expired click on screen while returning 408 on the wire.
    if (!signal.Task.Wait(confirmationMs)) signal.TrySetResult(false);
    if(signal.Task.Result)return true;
    if(Environment.TickCount64>=until)offer.Refusal=408;
    return false;
   } catch(InvalidOperationException){return false;}
   finally {
    signal.TrySetResult(false);
    Post(()=>{if(decision==signal) Decide(false);});
    Interlocked.Exchange(ref takingRequest,0);
   }
  }
  void Decide(bool allow) {
   if(pending==null)return;
   bool accepted=allow && Environment.TickCount64<deadline;
   bool delivered=decision.TrySetResult(accepted);
   pending=null;decision=null;
   tray.UpdateConnection();
   TopMost=false;
   clock.Stop();
   if(screen==Screen.Receive)Navigate(Screen.Nearby);
   else if(screen==Screen.Nearby)Render();
   sendFeedback.Text=accepted&&delivered?"已允许，等待传输。":"已拒绝或请求已过期。";
  }
  bool refreshOnRestore;
  bool InForeground => Visible && WindowState!=FormWindowState.Minimized;
  void UpdateDiscoveryMode(){
   LocalSendRuntime.SetBrowsing(InForeground && screen==Screen.Nearby);
   if(refreshOnRestore && InForeground){
    refreshOnRestore=false;
    Post(()=>{if(screen==Screen.Nearby || screen==Screen.Recent)Render();});
   }
  }
  void OnRuntimeChanged() => Post(()=>{
   if(screen!=Screen.Nearby)return;
   if(InForeground)Render();
   else refreshOnRestore=true;
  });
  void OnTextReceived(string alias,string text,CancellationToken lifetime) {
   if(IsDisposed || !IsHandleCreated) throw new InvalidOperationException("接收窗口不可用");
   // Return success only after the STA has actually updated the clipboard.
   Invoke(new Action(()=>{
    lifetime.ThrowIfCancellationRequested();
    var data=new DataObject();
    data.SetText(text,TextDataFormat.UnicodeText);
    Clipboard.SetDataObject(data,true,8,50);
    Remember(new ClipEntry(text),"来自"+alias);
    sendFeedback.Text="已接收来自 "+alias+" 的文字。";
    tray.ShowBalloon("已接收文字","来自 "+alias+"，可在最近记录查看。");
   }));
  }
  void OnFileReceived(string path)=>Post(()=>tray.ShowFileReceivedBalloon(path));
  void OnTransferRecorded(TransferResult row)=>Post(()=>{
   if(screen==Screen.Recent){
    if(InForeground)RefreshRecords();
    else refreshOnRestore=true;
   }
   if(row.Direction==TransferDirection.Inbound && row.Status==TransferStatus.Failed)
    tray.ShowTransferFailedBalloon(row.FileName,row.Reason);
  });
  internal void TogglePause(bool paused) {
   if(paused){
    LocalSendRuntime.Pause();
    if(pending!=null)Decide(false);
    if(screen is Screen.Compose or Screen.Receive)screen=Screen.Nearby;
    recipient=null;draft="";picked.Clear();
   }else LocalSendRuntime.Resume();
   settings.NearbyEnabled=!paused;
   settings.Save();
   tray.UpdateConnection();
   Render();
   sendFeedback.Text=paused || LocalSendRuntime.Running?"":"请检查网络后重试。";
  }
  void NetworkChanged(object sender,System.Net.NetworkInformation.NetworkAvailabilityEventArgs args){
   if(LocalSendRuntime.IsLoopback)return;
   Post(()=>{
    if(!settings.NearbyEnabled || closingForExit)return;
    if(!args.IsAvailable){
     LocalSendRuntime.Stop();
     if(pending!=null)Decide(false);
     if(screen is Screen.Receive or Screen.Compose)screen=Screen.Nearby;
    }else if(!LocalSendRuntime.Running)LocalSendRuntime.Resume();
    tray.UpdateConnection();
    Render();
   });
  }
  void Remember(ClipEntry item,string source){
   item.Source=source;history.Insert(0,item);
   if(history.Count>42){history[42].Dispose();history.RemoveAt(42);}
   if(screen==Screen.Recent)RefreshRecords();
  }
  void ReadClipboard(){
   if(Clipboard.ContainsImage()){
    using var image=Clipboard.GetImage();
    if(image!=null)Remember(new ClipEntry(new Bitmap(image)),"本机剪贴板");
   } else if(Clipboard.ContainsText())Remember(new ClipEntry(Clipboard.GetText()),"本机剪贴板");
   else sendFeedback.Text="剪贴板中没有文字或图片。";
  }
  internal void TraySendClipboard() { ShowFromTray(); Navigate(Screen.Nearby); sendFeedback.Text="选择设备后可手动粘贴文字或图片。"; }
  void SendFiles(LocalSendDevice peer,string[] files) {
   string alias = peer.Alias;
   sendFeedback.Text = "正在发送 " + files.Length + " 个文件到 " + alias + " …";
   bool cancelled = false;
   bool finished = false;
   // Same cancellation window as the Android progress dialog: a cancelled send stops before the
   // next file, and every file that never started gets its own 「已取消」 row.
   var progress = new Form {
    Text = "发送文件到 " + alias,
    StartPosition = FormStartPosition.CenterParent,
    FormBorderStyle = FormBorderStyle.FixedDialog,
    MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
    ClientSize = new Size(440, 164), BackColor = Bg, Font = Font,
    AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi
   };
   var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(18, 16, 18, 14) };
   body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
   body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
   body.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
   body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
   var label = new Label { Text = "正在准备 " + files.Length + " 个文件…", AutoSize = true, ForeColor = Ink, Margin = new Padding(0, 0, 0, 10) };
   var bar = new ProgressBar { Dock = DockStyle.Top, Height = 18, Minimum = 0, Maximum = 100, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 35 };
   var cancel = new Button { Text = "取消", Width = 92, Height = 32, Margin = new Padding(0) };
   var buttonRow = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Margin = new Padding(0, 12, 0, 0) };
   buttonRow.Controls.Add(cancel);
   body.Controls.Add(label, 0, 0);
   body.Controls.Add(bar, 0, 1);
   body.Controls.Add(new Panel { Dock = DockStyle.Fill }, 0, 2);
   body.Controls.Add(buttonRow, 0, 3);
   progress.Controls.Add(body);
   Action requestCancel = () => {
    if (finished) return;
    cancelled = true;
    cancel.Enabled = false;
    label.Text = "正在取消，已发出的文件会保留…";
   };
   cancel.Click += (s, e) => requestCancel();
   progress.FormClosing += (s, e) => {
    if (finished) return;
    e.Cancel = true;
    requestCancel();
   };
   var lifetime=LocalSendRuntime.Lifetime;
   progress.Show(this);
   new Thread(() => {
    var result = LocalSendRuntime.SendFiles(peer, files,
        (name, fraction) => Post(() => {
         if (progress.IsDisposed || finished || cancelled) return;
         if (bar.Style != ProgressBarStyle.Continuous) bar.Style = ProgressBarStyle.Continuous;
         int percent = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
         label.Text = "正在发送 " + ShortFileName(name, 20) + " · " + percent + "%";
         bar.Value = Math.Clamp(percent, 0, 100);
        }),
        () => cancelled, lifetime, () => Post(() => {
         if (progress.IsDisposed || finished || cancelled) return;
         label.Text = "等待对方确认接收 " + files.Length + " 个文件…";
        }));
    Post(() => {
     finished = true;
     try { if (!progress.IsDisposed) progress.Close(); } catch (Exception) { }
     if(lifetime.IsCancellationRequested)return;
     Navigate(Screen.Recent);
     sendFeedback.Text = SendResultLine(result, alias);
     if (result != null && result.FailureDetails.Count > 0) ShowFileSendResult(result, alias);
    });
   }) { IsBackground = true }.Start();
  }

  static string SendResultLine(LocalSendService.SendResult result, string alias) {
   int sent = result?.Sent ?? 0;
   int failed = result?.Failed?.Count ?? 0;
   int cancelledFiles = 0;
   if (result?.Files != null) {
    foreach (var file in result.Files) if (file.Status == TransferStatus.Cancelled) cancelledFiles++;
   }
   if (cancelledFiles > 0) {
    return "已发送 " + sent + " 个，" + cancelledFiles + " 个已取消" +
        (failed > 0 ? "，" + failed + " 个失败" : "") + "（" + alias + "）。";
   }
   return failed > 0
       ? "已发送 " + sent + " 个，" + failed + " 个失败（" + alias + "）。"
       : "已发送 " + sent + " 个文件到 " + alias + "。";
  }

  void Post(Action action) {
   try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => Safe(action))); } catch (Exception) { }
  }

  internal void ShowFileSendResult(LocalSendService.SendResult result, string alias) {
   sendFeedback.Text = SendResultLine(result, alias);
   if (result == null || result.FailureDetails.Count == 0) return;
   using var dialog = new Form {
    Text = "文件发送结果", StartPosition = FormStartPosition.CenterScreen,
    ClientSize = new Size(Px(520), Px(285)), MinimumSize = new Size(Px(360), Px(230)), ShowInTaskbar = false,
    AutoScaleMode = AutoScaleMode.None, Font = Font,
   };
   var details = new TextBox {
    Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
    Text = sendFeedback.Text + "\r\n\r\n" + string.Join("\r\n", result.FailureDetails),
   };
   var close = new Button { Text = "关闭", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK, Height = Px(36) };
   dialog.Controls.Add(details);
   dialog.Controls.Add(close);
   dialog.AcceptButton = close;
   dialog.CancelButton = close;
   if (Visible) dialog.ShowDialog(this); else dialog.ShowDialog();
  }

  void Safe(Action action) { try { if (!IsDisposed) action(); } catch (Exception error) { sendFeedback.Text = error.Message; } }

  void OnFormClosing(object sender, FormClosingEventArgs e) {
   if (closingForExit || !settings.CloseToTray || e.CloseReason == CloseReason.WindowsShutDown) return;
   if (e.CloseReason == CloseReason.UserClosing) {
    e.Cancel = true;
    if (pending!=null) Decide(false);
    Hide();
    tray.ShowBalloon("仍在后台运行", "Seesea 已最小化到托盘；右键托盘图标可以退出。");
   }
  }

  internal void ShowFromTray() {
   if (IsDisposed) return;
   if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
   ShowInTaskbar = true;
   Show();
   Activate();
   BringToFront();
  }



  internal void ExitApplication() {
   closingForExit = true;
   tray.Dispose();
   Close();
  }

  internal bool ClosingForExit => closingForExit;


  static bool ReadAutoStart() {
   try {
    using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
    return key?.GetValue("PenguinClipboardSync") != null;
   } catch (Exception) { return false; }
  }

  static void WriteAutoStart(bool enabled) {
   try {
    using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
    if (key == null) return;
    if (enabled) key.SetValue("PenguinClipboardSync", "\"" + Environment.ProcessPath + "\"");
    else key.DeleteValue("PenguinClipboardSync", false);
   } catch (Exception) { }
  }

  static string Preview(string text) {
   if (string.IsNullOrEmpty(text)) return "";
   string flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
   return flat.Length > 60 ? flat.Substring(0, 60) + "…" : flat;
  }

  // ---------------------------------------------------------------- small models

  internal sealed class ClipEntry : IDisposable {
   internal string Source;
   internal readonly string Text;
   internal readonly Bitmap Picture;
   internal readonly DateTime Stamp = DateTime.Now;
   internal ClipEntry(string text) { Text = text ?? ""; }
   internal ClipEntry(Bitmap picture) { Picture = picture; }
   internal bool SameContent(ClipEntry other) {
    if (other == null) return false;
    if (Picture != null || other.Picture != null) return Picture != null && other.Picture != null;
    return string.Equals(Text, other.Text, StringComparison.Ordinal);
   }
   public override string ToString() {
    string stamp = Stamp.ToString("HH:mm");
    if (Picture != null) return stamp + "  [图片] " + Picture.Width + "×" + Picture.Height;
    string flat = (Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
    return stamp + "  " + (flat.Length > 44 ? flat.Substring(0, 44) + "…" : flat);
   }
   public void Dispose() { Picture?.Dispose(); }
  }
 }

 // ---------------------------------------------------------------- custom controls


 internal static class RoundedAction {
  internal static GraphicsPath Shape(Rectangle rect, int radius) {
   var path = new GraphicsPath();
   int d = Math.Max(2, radius * 2);
   if (rect.Width < d || rect.Height < d) { path.AddRectangle(rect); return path; }
   path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
   path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
   path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
   path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
   path.CloseFigure();
   return path;
  }
 }
}
