// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.IO;
using System.Text.Json;

namespace Penguin.ClipboardSync {
 // Desktop-only preferences, kept beside the synchronized node state but never sent to peers.
 internal sealed class DesktopSettings {
  internal bool NearbyEnabled {get;set;}=true;
  internal bool CloseToTray {get;set;}=true;
  internal bool MinimizeToTray {get;set;}
  internal int HistoryLimit {get;set;}=200;
  internal string Theme {get;set;}="system";
  internal bool TrayHintShown {get;set;}
  internal string DeviceAlias { get; private set; }
  internal static bool ValidAlias(string value) =>
   !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 32 &&
   !Array.Exists(value.ToCharArray(), char.IsControl);

  internal bool Rename(string value) {
   if (!ValidAlias(value)) return false;
   var old = DeviceAlias;
   DeviceAlias = value.Trim();
   if (Save()) return true;
   DeviceAlias = old;
   return false;
  }
  string path="";

  internal static DesktopSettings Load(string stateDirectory){
   var settings=new DesktopSettings();
   try{
    if(string.IsNullOrEmpty(stateDirectory))return settings;
    string file=Path.Combine(stateDirectory,"desktop-ui.json");
    settings.path=file;
    if(!File.Exists(file))return settings;
    using var document=JsonDocument.Parse(File.ReadAllText(file));
    var root=document.RootElement;
    if(root.TryGetProperty("deviceAlias",out var alias) && alias.ValueKind==JsonValueKind.String &&
       ValidAlias(alias.GetString()))settings.DeviceAlias=alias.GetString().Trim();
    if(root.TryGetProperty("nearbyEnabled",out var nearby)&&nearby.ValueKind==JsonValueKind.False)settings.NearbyEnabled=false;
    if(root.TryGetProperty("closeToTray",out var closeToTray)&&closeToTray.ValueKind==JsonValueKind.True)settings.CloseToTray=true;
    if(root.TryGetProperty("closeToTray",out closeToTray)&&closeToTray.ValueKind==JsonValueKind.False)settings.CloseToTray=false;
    if(root.TryGetProperty("minimizeToTray",out var minimize)&&(minimize.ValueKind==JsonValueKind.True||minimize.ValueKind==JsonValueKind.False))settings.MinimizeToTray=minimize.GetBoolean();
    if(root.TryGetProperty("historyLimit",out var limit)&&limit.ValueKind==JsonValueKind.Number)settings.HistoryLimit=Math.Max(0,Math.Min(2000,limit.GetInt32()));
    if(root.TryGetProperty("theme",out var theme)&&theme.ValueKind==JsonValueKind.String){
     string value=theme.GetString();
     if(value=="light"||value=="dark"||value=="system")settings.Theme=value;
    }
    if(root.TryGetProperty("trayHintShown",out var hint)&&hint.ValueKind==JsonValueKind.True)settings.TrayHintShown=true;
   }catch(IOException){}catch(JsonException){}catch(UnauthorizedAccessException){}catch(ArgumentException){}
   return settings;
  }

  internal bool Save(){
   if(path.Length==0)return false;
   try{
    string directory=Path.GetDirectoryName(path);
    if(!string.IsNullOrEmpty(directory))Directory.CreateDirectory(directory);
    string temporary=path+".tmp";
    File.WriteAllText(temporary,JsonSerializer.Serialize(new{
     schema=1,
     deviceAlias=DeviceAlias,
     nearbyEnabled=NearbyEnabled,
     closeToTray=CloseToTray,
     minimizeToTray=MinimizeToTray,
     historyLimit=HistoryLimit,
     theme=Theme,
     trayHintShown=TrayHintShown,
     hotspotAuto=false
    }));
    File.Move(temporary,path,true);
    return true;
   }catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
  }
 }
}
