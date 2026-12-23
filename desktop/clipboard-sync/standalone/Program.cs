// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Penguin.ClipboardSync {
 internal static class Program {
  [STAThread]
  private static void Main(string[] args) {
   string stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PenguinClipboardSync", "state");
   string name = null;
   bool startHidden = false;
   bool selfCheck = false;
   string selfCheckOutput = null;
   for (int i = 0; i < args.Length; i++) {
    string arg = args[i];
    if (arg == "--hidden") { startHidden = true; continue; }
    if (arg == "--state-dir" && i + 1 < args.Length) { stateDirectory = args[++i]; continue; }
    if (arg.StartsWith("--state-dir=", StringComparison.Ordinal)) { stateDirectory = arg.Substring("--state-dir=".Length); continue; }
    if (arg == "--self-check") { selfCheck = true; continue; }
    if (arg.StartsWith("--self-check=", StringComparison.Ordinal)) { selfCheck = true; selfCheckOutput = arg.Substring("--self-check=".Length); continue; }
    if (arg == "--name" && i + 1 < args.Length) { name = args[++i]; continue; }
    if (arg.StartsWith("--name=", StringComparison.Ordinal)) { name = arg.Substring("--name=".Length); continue; }
   }

   if (selfCheck) {
    selfCheckOutput ??= Path.Combine(Path.GetTempPath(), "penguin-clipboard-selfcheck.txt");
    Environment.ExitCode = SelfCheck.Run(selfCheckOutput);
    return;
   }

   using var mutex = new Mutex(true, @"Local\PenguinClipboardSync.Instance", out bool created);
   if (!created) {
    ActivateExisting();
    return;
   }

   Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
   Application.EnableVisualStyles();
   Application.SetCompatibleTextRenderingDefault(false);

   ClientForm form;
   try {
    form = new ClientForm(stateDirectory, name);
   } catch (Exception error) {
    MessageBox.Show("启动失败：" + error.Message, "Seesea", MessageBoxButtons.OK, MessageBoxIcon.Error);
    return;
   }

   if (startHidden) {
    // Autostart: keep the window out of the taskbar until the user opens it from the tray.
    form.WindowState = FormWindowState.Minimized;
    form.ShowInTaskbar = false;
    Application.Run(new ApplicationContext(form));
   } else {
    Application.Run(form);
   }
   mutex.ReleaseMutex();
  }

  static void ActivateExisting() {
   for (int attempt = 0; attempt < 20; attempt++) {
    foreach (var process in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName)) {
     var handle = process.MainWindowHandle;
     if (handle == IntPtr.Zero) continue;
     ShowWindow(handle, 9);
     SetForegroundWindow(handle);
     return;
    }
    Thread.Sleep(100);
   }
  }

  [System.Runtime.InteropServices.DllImport("user32.dll")]
  private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
  [System.Runtime.InteropServices.DllImport("user32.dll")]
  private static extern bool SetForegroundWindow(IntPtr hWnd);
 }
}
