// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Penguin.ClipboardSync {
 public sealed partial class ClientForm {
  bool dark;
  Color Bg => dark ? Hex(0x11141b):Hex(0xf2f5fa);
  Color Surface => dark ? Hex(0x1e232d):Color.White;
  Color Ink => dark ? Hex(0xf4f7ff):Hex(0x192333);
  Color Muted => dark ? Hex(0xb2bfd5):Hex(0x53637a);
  Color Blue => dark ? Hex(0xa8c7ff):Hex(0x245ff3);
  Color Tint => dark ? Hex(0x284574):Hex(0xe3eeff);
  Color Track => dark ? Hex(0x2b3444):Hex(0xe5ecf7);
  Color Alert => dark ? Hex(0xffb08b):Hex(0xb23b20);
  static Color Hex(int value)=>Color.FromArgb(value|unchecked((int)0xff000000));
  int Px(int units)=>(int)Math.Round(units*DeviceDpi/96d);
  static Font Type(float size,bool bold=false)=>new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular);
  readonly Panel rail=new Panel();
  readonly Tile sheet=new Tile();
  readonly Panel body=new Panel{AutoScroll=true};
  readonly Panel head=new Panel();
  int next;
  readonly Dictionary<string, Font> fonts=new();
  Font Face(float size,bool bold=false){
   string key=size.ToString()+bold;
   if(!fonts.TryGetValue(key,out var font))fonts[key]=font=Type(size,bold);
   return font;
  }
  void InitView(){
   DoubleBuffered=true;
   var work=System.Windows.Forms.Screen.FromPoint(Cursor.Position).WorkingArea;
   SetMinimum(work);
   ClientSize=new Size(Math.Min(Px(1080),work.Width-Px(48)),Math.Min(Px(670),work.Height-Px(64)));
   Controls.Add(rail); Controls.Add(sheet);
   sheet.Controls.Add(head);sheet.Controls.Add(body);sheet.Controls.Add(sendFeedback);
   rail.TabIndex=0;sheet.TabIndex=1;head.TabIndex=0;body.TabIndex=1;
   Resize+=(_,_)=>LayoutChrome();
   DpiChanged+=(_,e)=>BeginInvoke(new Action(()=>{
    if (IsDisposed || Disposing || !IsHandleCreated) return;
    SuspendLayout();
    try {
     SetMinimum(System.Windows.Forms.Screen.FromControl(this).WorkingArea);
     LayoutChrome();
     Render();
    } finally { ResumeLayout(true); }
   }));
   FormClosed+=(_,_)=>{foreach(var font in fonts.Values)font.Dispose();};
   LayoutChrome();
  }
  void SetMinimum(Rectangle work){
   MinimumSize=new Size(Math.Min(Px(656),work.Width),Math.Min(Px(418),work.Height));
  }
  internal static (int edge,int side,int pad) Chrome(int width,int dpi){
   int Scale(int units)=>(int)Math.Round(units*dpi/96d);
   if(width<Scale(760))return (Scale(8),Scale(154),Scale(12));
   return (Scale(14),Math.Clamp(width/5,Scale(180),Scale(228)),width<Scale(930)?Scale(23):Scale(40));
  }
  void LayoutChrome(){
   if(WindowState==FormWindowState.Minimized)return;
   var (edge,side,pad)=Chrome(ClientSize.Width,DeviceDpi);
   rail.SetBounds(edge,edge,side-edge*2,Math.Max(1,ClientSize.Height-edge*2));
   sheet.SetBounds(side,edge,Math.Max(1,ClientSize.Width-side-edge),rail.Height);
   sheet.Radius=Px(24);
   head.SetBounds(pad,Px(24),sheet.Width-pad*2,Px(64));
   body.SetBounds(pad,Px(90),head.Width,sheet.Height-Px(142));
   sendFeedback.SetBounds(pad,sheet.Height-Px(47),head.Width,Px(32));
  }
  bool IsDark(){
   if(settings.Theme!="system")return settings.Theme=="dark";
   try {return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",1) is int v && v==0;}
   catch(Exception){return false;}
  }
  static void Clear(Control p){while(p.Controls.Count!=0)p.Controls[0].Dispose();}
  void Navigate(Screen to){
   if(pending!=null && to!=Screen.Receive) {Decide(false); }
   screen=to;sendFeedback.Text="";Render();
  }
  void Render(){
   if(IsDisposed)return;
   UpdateDiscoveryMode();
   dark=IsDark();
   BackColor=rail.BackColor=Bg;
   sheet.Fill=Surface;sheet.BackColor=Bg;
   head.BackColor=body.BackColor=sendFeedback.BackColor=Surface;sendFeedback.ForeColor=Muted;
   sheet.Invalidate();
   SuspendLayout();body.SuspendLayout();
   try {
    Clear(rail);Clear(head);Clear(body);next=0;
    body.AutoScrollPosition=Point.Empty;
    RailButton("附近设备","\uE772",Screen.Nearby,0);
    RailButton("最近记录","\uE81C",Screen.Recent,1);
    var power=Button(rail,settings.NearbyEnabled?"关闭多端互联":"开启多端互联",()=>TogglePause(settings.NearbyEnabled),
     0,124,0,46,!settings.NearbyEnabled);
    power.Glyph="\uE7E8";
    var local=Button(rail,"设置  ·  本机",()=>Navigate(Screen.Preferences),0,0,0,40);
    local.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
    local.SetBounds(0,rail.Height-Px(82),rail.Width,Px(38));
    local.Fill=screen==Screen.Preferences?Tint:Bg;
    var name=LabelAt(rail,deviceName,11,Ink,8,0,0,32);
    name.Top=rail.Height-Px(40);name.Anchor=AnchorStyles.Left|AnchorStyles.Bottom|AnchorStyles.Right;
    name.TextAlign=ContentAlignment.MiddleCenter;
    EnableRename(name);
    switch(screen){
     case Screen.Nearby: Nearby();break;
     case Screen.Recent: Recent();break;
     case Screen.Receive: Receive();break;
     case Screen.Compose: Compose();break;
     case Screen.Preferences: Preferences();break;
    }
   } finally {body.ResumeLayout(true); ResumeLayout(true);}
  }
  void RailButton(string title,string icon,Screen dest,int index){
   var b=Button(rail,title,()=>Navigate(dest),0,8+index*56,0,50);
   bool active=screen==dest || dest==Screen.Nearby && screen is Screen.Receive or Screen.Compose;
   b.Glyph=icon;b.Fill=active?Tint:Bg;b.ForeColor=active?Blue:Ink;b.Font=Face(11.5f);
  }
  void Place(Control parent,Control control,int x,int y,int w,int h){
   int left=x<0?parent.ClientSize.Width+Px(x):Px(x);
   int width=w<=0?parent.ClientSize.Width-left+Px(w):Px(w);
   control.SetBounds(left,Px(y),Math.Max(1,width),Px(h));
   control.Anchor=AnchorStyles.Top|(x<0?AnchorStyles.Right:w<=0?AnchorStyles.Left|AnchorStyles.Right:AnchorStyles.Left);
   control.TabIndex=parent.Controls.Count;
   parent.Controls.Add(control);
  }
  Label LabelAt(Control p,string text,float size,Color color,int x,int y,int width,int h,bool bold=false){
   var label=new Label{Text=text,UseMnemonic=false,AutoEllipsis=true,Font=Face(size,bold),BackColor=Color.Transparent,ForeColor=color,TextAlign=ContentAlignment.MiddleLeft};
   Place(p,label,x,y,width,h);return label;
  }
  Chip Button(Control p,string title,Action action,int x,int y,int width,int h,bool primary=false){
   var b=new Chip{Text=title,AccessibleName=title,Fill=primary?Blue:Tint,ForeColor=primary?(dark?Bg:Color.White):Blue,Font=Face(10.5f)};
   b.Click+=(_,_)=>Safe(action);
   Place(p,b,x,y,width,h);return b;
  }
  void Heading(string title,string back=null,Action action=null){
   LabelAt(head,title,21,Ink,0,0,-148,56);
   if(back!=null)Button(head,back,action,-144,6,144,42).Fill=Surface;
  }
  Tile Add(int height,Color fill,int gap=6,int radius=18){
   var panel=new Tile{Radius=Px(radius),BackColor=Surface,Fill=fill};
   Place(body,panel,0,next,-2,height);next+=height+gap;return panel;
  }
  void Caption(string text){
   LabelAt(body,text,10.5f,Blue,0,next,-6,35,true);next+=40;
  }
  void Hint(string text){
   LabelAt(body,text,10,Muted,4,next,-8,42);next+=44;
  }
  void EnableRename(Label label){
   label.Cursor=Cursors.Hand;
   label.AccessibleName="更改本机名称";
   label.Click+=(_,_)=>EditDeviceName();
  }
  void EditDeviceName(){
   using var dialog=new Form{
    Text="更改本机名称",StartPosition=FormStartPosition.CenterParent,
    FormBorderStyle=FormBorderStyle.FixedDialog,ShowInTaskbar=false,
    MinimizeBox=false,MaximizeBox=false,BackColor=Surface,ForeColor=Ink,
    ClientSize=new Size(Px(360),Px(166))
   };
   var edit=new TextBox{Text=deviceName,MaxLength=32,BackColor=Bg,ForeColor=Ink,
    Font=Face(12),AccessibleName="本机名称"};
   edit.SetBounds(Px(20),Px(20),Px(320),Px(34));dialog.Controls.Add(edit);
   var hint=LabelAt(dialog,"附近设备会看到这个名称，最多 32 个字符。",10,Muted,20,56,-20,36);
   var cancel=new System.Windows.Forms.Button{Text="取消",DialogResult=DialogResult.Cancel};
   var save=new System.Windows.Forms.Button{Text="保存",BackColor=Blue,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
   save.FlatAppearance.BorderSize=0;
   cancel.SetBounds(Px(150),Px(108),Px(90),Px(38));
   save.SetBounds(Px(250),Px(108),Px(90),Px(38));
   dialog.Controls.AddRange(new Control[]{cancel,save});
   dialog.AcceptButton=save;dialog.CancelButton=cancel;
   save.Click+=(_,_)=>{
    if(!DesktopSettings.ValidAlias(edit.Text)){hint.Text="请输入有效名称。";edit.Focus();return;}
    if(!settings.Rename(edit.Text)){hint.Text="保存失败，请检查本机设置目录。";return;}
    deviceName=settings.DeviceAlias;
    LocalSendRuntime.Rename(deviceName);
    dialog.DialogResult=DialogResult.OK;
   };
   dialog.Shown+=(_,_)=>{edit.Focus();edit.SelectAll();};
   if(dialog.ShowDialog(this)==DialogResult.OK)Render();
  }
  void Hero(string title,string subtitle,string action,Action click){
   var tile=Add(176,dark?Hex(0x253950):Hex(0xdceeff),14,22);
   tile.End=dark?Hex(0x325278):Hex(0xadd1ed);tile.Art=standing;
   var heading=LabelAt(tile,title,20,Ink,26,23,-163,54);
   if(screen==Screen.Nearby)EnableRename(heading);
   LabelAt(tile,subtitle,10,Ink,27,74,-152,31);
   var b=Button(tile,action,click,27,114,action=="刷新"?105:150,40);
   if(action=="刷新")b.Glyph="\uE72C";
   b.Fill=Surface;
  }
  Tile Row(string name,string detail,string glyph,string action,Action click,bool warning=false,Action remove=null){
   var tile=Add(79,Bg,5);
   var disk=new Tile{Fill=glyph=="\uE8A5"?Hex(0xffe5d0):glyph=="\uEB9F"?Hex(0xd4f3e9):Tint,BackColor=Bg,Radius=Px(19)};
   Place(tile,disk,15,19,40,40);
   var stamp=LabelAt(disk,glyph,14,glyph=="\uE8A5"?Hex(0xa24a12):glyph=="\uEB9F"?Hex(0x126455):Blue,0,0,40,40);
   stamp.Font=FaceIcon();stamp.TextAlign=ContentAlignment.MiddleCenter;
   int tail=action==null?20:action.Length>5?142:116;
   if(remove!=null){Button(tile,"删除",remove,-91,18,76,42);tail+=86;}
   var title=LabelAt(tile,glyph is "\uEB9F" or "\uE8A5"?ShortFileName(name,64):name,11.5f,Ink,66,11,-tail,29);
   title.AccessibleName=name;
   LabelAt(tile,detail,10f,warning?Alert:Muted,66,40,-tail,28);
   if(action!=null)Button(tile,action,click,-tail+4,18,tail-18-(remove==null?0:86),42);
   return tile;
  }
  // Keep both ends of long camera names, including the extension. Never slice
  // a surrogate pair or a composed text element.
  internal static string ShortFileName(string name,int limit){
   if(string.IsNullOrEmpty(name)||name.Length<=limit)return name;
   var offsets=System.Globalization.StringInfo.ParseCombiningCharacters(name);
   if(offsets.Length<=limit)return name;
   int tail=Math.Min(16,limit/2);
   return name[..offsets[limit-tail-1]]+"…"+name[offsets[^tail]..];
  }
  internal static string[] DistinctFiles(IEnumerable<string> paths)=>
    paths.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();

  // Native child HWNDs (the labels, icon and button) must also accept drops.
  void FileDropTarget(Control control,Action<string[]> select){
   control.AllowDrop=true;
   control.DragEnter+=(_,e)=>e.Effect=e.Data?.GetDataPresent(DataFormats.FileDrop)==true
    ? e.AllowedEffect & DragDropEffects.Copy : DragDropEffects.None;
   control.DragDrop+=(_,e)=>Safe(()=>{
    if((e.AllowedEffect & DragDropEffects.Copy)==0 || e.Data?.GetData(DataFormats.FileDrop) is not string[] files)return;
    var paths=DistinctFiles(files);
    if(paths.Length==0){sendFeedback.Text="请拖入文件，文件夹暂不支持。";return;}
    e.Effect=DragDropEffects.Copy;
    select(paths);
   });
   foreach(Control child in control.Controls)FileDropTarget(child,select);
  }
  Font FaceIcon(){
   if(!fonts.TryGetValue("icon",out var f))fonts["icon"]=f=new Font("Segoe MDL2 Assets",15f);return f;
  }
  void Nearby(){
   if(!LocalSendRuntime.Running){
    Heading("附近设备");
    if(LocalSendRuntime.Paused){
     Hero(deviceName,"多端互联已关闭，不再发现或接收。","查看最近记录",()=>Navigate(Screen.Recent));
    }else{
     Hero(deviceName,"等待网络连接，连接后将自动恢复。","重新连接",()=>TogglePause(false));
    }
    return;
   }
   Heading("附近设备",pending==null?"接收请求":"接收请求 (1)",()=>Navigate(Screen.Receive));
   Hero(deviceName,"多端互联已开启 · 仅限同一网络","刷新",()=>{
    LocalSendRuntime.RefreshDiscovery();
    sendFeedback.Text="正在查找附近设备…";
   });
   Caption("选择接收设备");
   var peers=LocalSendRuntime.Peers.Where(x=>!string.IsNullOrEmpty(x.Host)).OrderBy(p=>p.Alias).ToArray();
   if(peers.Length==0)Row("未发现附近设备","请连接同一网络并在对方设备上打开附近互传。","\uE968",null,null);
   foreach(var p in peers){
    var card=Row(p.Alias,p.Model+" · "+p.Host,p.DeviceType=="mobile"?"\uE8EA":"\uE7F8","发送",()=>{
     recipient=p;kind=0;draft="";picked.Clear();Navigate(Screen.Compose);
    });
    FileDropTarget(card,paths=>{
     recipient=p;kind=1;draft="";picked.Clear();screen=Screen.Compose;
     AddSelection(paths);
    });
   }
   Hint("可把文件拖到设备卡片上，核对后点发送。");
  }
  void Receive(){
   Heading("接收请求",pending==null?"返回":"拒绝并返回",()=>Navigate(Screen.Nearby));
   if(pending==null){Hero("暂无接收请求","收到新请求时将提示你确认。","查看附近设备",()=>Navigate(Screen.Nearby));return;}
   var offer=pending;
   Caption("来自 "+offer.Sender+" · "+offer.Host);
   // Keep the decision visible at minimum window height, even for a single photo.
   var bar=Add(57,Surface);
   Button(bar,"拒绝",()=>Decide(false),0,4,84,46);
   Button(bar,offer.Text==null?"接收全部":"接收文字",()=>Decide(true),-132,4,132,46,true);
   if(offer.Text!=null){
    Caption("文字 · 接收后将写入本机剪贴板");
    Row(Preview(offer.Text),offer.Text.Length+" 个字符","\uE8C8",null,null);
   }else{
    Caption(offer.Files.Length+" 个文件 · "+FileDigest.FormatBytes(offer.Files.Sum(x=>x.Size)));
    foreach(var file in offer.Files)Row(file.Name,FileDigest.FormatBytes(file.Size),FileIcon(file.Name),null,null);
   }
  }
  static string FileIcon(string name)=>new[]{".png",".jpg",".jpeg",".webp",".gif",".bmp"}.Contains(Path.GetExtension(name).ToLowerInvariant())?"\uEB9F":"\uE8A5";
  void Segments(string[] names,int index,Action<int> change){
   var strip=Add(54,Track,13,25);
   strip.Anchor=AnchorStyles.Top|AnchorStyles.Left;strip.Width=Px(342);
   for(int i=0;i<names.Length;i++){
    int item=i;
    var b=Button(strip,(i==index?"✓  ":"")+names[i],()=>change(item),4,4,98,46,i==index);
    if(i!=index){b.Fill=Track;b.ForeColor=Ink;}
    b.Anchor=AnchorStyles.Left|AnchorStyles.Top;
   }
   void ResizeTabs(){
    int w=(strip.Width-Px(8))/names.Length;
    for(int i=0;i<names.Length;i++)strip.Controls[i].SetBounds(Px(4)+i*w,Px(4),w,Px(46));
   }
   strip.Resize+=(_,_)=>ResizeTabs();ResizeTabs();
  }
  void Compose(){
   Heading(kind==0?"发送文字":"选择文件","取消",()=>Navigate(Screen.Nearby));
   Segments(new[]{"文字","文件"},kind,i=>{if(kind!=i){kind=i;picked.Clear();Render();}});
   Caption("发送到");
   var target=recipient;
   Row(target.Alias,target.Model+" · "+target.Host,"\uE772","更换",()=>Navigate(Screen.Nearby));
   if(kind==0){
    var entry=Add(137,Bg);
    var edit=new TextBox{Multiline=true,MaxLength=LocalSendService.MaxClipboardBytes,ScrollBars=ScrollBars.Vertical,PlaceholderText="输入文字，或在此粘贴",Text=draft,BackColor=Bg,ForeColor=Ink,BorderStyle=BorderStyle.None};
    Place(entry,edit,16,14,-16,111);
    edit.TextChanged+=(_,_)=>draft=edit.Text;
    var bar=Add(50,Surface);
    Button(bar,"粘贴文字",()=>edit.Paste(),0,2,114,44);
    Button(bar,"发送",()=>{
     if(string.IsNullOrWhiteSpace(draft)){sendFeedback.Text="请先输入文字。";return;}
     if(!PeerPlatform.IsIPhone(target)&&System.Text.Encoding.UTF8.GetByteCount(draft)>LocalSendService.MaxClipboardBytes){
      sendFeedback.Text="文字超过 256 KB，请分段发送。";return;
     }
     SendMessage(target,draft);
    },-104,2,104,44,true);
   } else {
    const string label="文件";
    var drop=Add(picked.Count>0?66:155,Surface);
    drop.Dashed=Tint;
    if(picked.Count==0){
     var hint=LabelAt(drop,"把"+label+"拖到这里",15,Ink,10,15,-10,38);
     hint.TextAlign=ContentAlignment.MiddleCenter;
     var small=LabelAt(drop,"可以一次添加多个"+label,10,Muted,10,51,-10,29);
     small.TextAlign=ContentAlignment.MiddleCenter;
    }
    var browse=Button(drop,"选择"+label,()=>{
     using var chooser=new OpenFileDialog {Title="选择"+label,Multiselect=true,Filter="全部文件|*.*"};
     if(chooser.ShowDialog(this)==DialogResult.OK)AddSelection(chooser.FileNames);
    },0,picked.Count>0?11:90,118,44,true);
    void Center()=>browse.Left=(drop.Width-browse.Width)/2;
    drop.Resize+=(_,_)=>Center();Center();
    FileDropTarget(drop,AddSelection);
    var actions=Add(50,Surface);
    Button(actions,"发送剪贴板文件",()=>{
     if(Clipboard.ContainsFileDropList()){
      var files=DistinctFiles(Clipboard.GetFileDropList().Cast<string>());
      if(files.Length==0){sendFeedback.Text="剪贴板中没有可发送的文件。";return;}
      Navigate(Screen.Recent);SendFiles(target,files);return;
     }
     using var bitmap=Clipboard.GetImage();
     if(bitmap==null){sendFeedback.Text="剪贴板中没有文件或图片。";return;}
     using var data=new MemoryStream();bitmap.Save(data,System.Drawing.Imaging.ImageFormat.Png);
     var bytes=data.ToArray();
     Navigate(Screen.Recent);
     var lifetime=LocalSendRuntime.Lifetime;
     Task.Run(()=>LocalSendRuntime.SendClipboardImage(target,bytes,lifetime));
    },0,3,156,44);
    if(picked.Count>0)Button(actions,"发送 ("+picked.Count+")",()=>{
     var paths=picked.ToArray();picked.Clear();Navigate(Screen.Recent);SendFiles(target,paths);
    },-145,3,145,44,true);
    foreach(var path in picked)Row(Path.GetFileName(path),path,FileIcon(path),"移除",()=>{picked.Remove(path);Render();});
   }
   Hint("通过 LocalSend 在局域网内传输。");
  }
  void AddSelection(string[] paths){
   var seen=new HashSet<string>(picked,StringComparer.OrdinalIgnoreCase);
   foreach(var path in paths)
    if(seen.Add(path)&&File.Exists(path))picked.Add(path);
   Render();
   sendFeedback.Text=picked.Count==0?"未发现可添加的文件。":"已选择 "+picked.Count+" 项。";
  }
  void SendMessage(LocalSendDevice peer,string text){
   var item=new ClipEntry(text);
   Remember(item,"等待 "+peer.Alias+" 确认");
   Navigate(Screen.Recent);
   var lifetime=LocalSendRuntime.Lifetime;
   Task.Run(()=>{
    bool ok=LocalSendRuntime.SendText(peer,text,lifetime);
    Post(()=>{
     item.Source=ok?"已发送到"+peer.Alias:lifetime.IsCancellationRequested?"已取消":"发送失败 · "+peer.Alias;
     if(screen==Screen.Recent)RefreshRecords();
    });
   });
  }
  void Recent(){
   Heading("最近记录");
   RefreshRecords();
  }
  void RefreshRecords(){
   int old=-body.AutoScrollPosition.Y;
   body.SuspendLayout();
   try{
    body.AutoScrollPosition=Point.Empty;Clear(body);next=0;
    Segments(new[]{"全部","剪贴板","文件"},filter,i=>{filter=i;body.AutoScrollPosition=Point.Empty;RefreshRecords();});
    var rows=new List<(DateTime stamp,Action show)>();
    if(filter!=2)foreach(var item in history){
     var clip=item;
     string label=clip.Picture==null?Preview(clip.Text):"图片 · "+clip.Picture.Width+" × "+clip.Picture.Height;
     rows.Add((clip.Stamp,()=>Row(label,clip.Source+" · "+clip.Stamp.ToString("HH:mm"),"\uE8C8","复制",()=>{
      if(clip.Picture!=null)Clipboard.SetImage(clip.Picture);else Clipboard.SetText(clip.Text);
      sendFeedback.Text="已复制到剪贴板。";
     },remove:()=>{history.Remove(clip);clip.Dispose();RefreshRecords();})));
    }
    if(filter!=1){
     var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
     foreach(var record in LocalSendRuntime.Transfers(LocalSendRuntime.VisibleTransfers)){
      var r=record;seen.Add(r.Path);
      string direction=r.Direction==TransferDirection.Inbound?"来自":"发送到";
      string detail=direction+r.PeerAlias+" · "+r.SizeText+" · "+r.When.ToString("HH:mm")+" · "+r.StatusText;
      rows.Add((r.When,()=>Row(r.FileName,detail,FileIcon(r.FileName),"打开所在文件夹",()=>ExplorerTarget.Open(r.Path,LocalSendRuntime.ReceivedDirectory),
       remove:()=>DeleteRecord(r,r.Path))));
     }
     foreach(var path in LocalSendRuntime.RecentFiles(12)){
      if(!seen.Add(path))continue;
      var when=File.GetLastWriteTime(path);
      rows.Add((when,()=>Row(Path.GetFileName(path),"历史文件 · "+when.ToString("HH:mm"),FileIcon(path),"打开所在文件夹",()=>ExplorerTarget.Open(path,LocalSendRuntime.ReceivedDirectory),remove:()=>DeleteRecord(null,path))));
     }
    }
    DateTime date=DateTime.MinValue;
    foreach(var row in rows.OrderByDescending(x=>x.stamp)){
     if(row.stamp.Date!=date){date=row.stamp.Date;Caption(date==DateTime.Today?"今天":date==DateTime.Today.AddDays(-1)?"昨天":date.ToString("yyyy-MM-dd"));}
     row.show();
    }
    if(rows.Count==0)Hint("暂无记录。完成传输或手动读取剪贴板后，内容将在这里显示。");
    var tools=Add(53,Surface);
    Button(tools,"读取剪贴板",ReadClipboard,0,4,123,42);
    Button(tools,"清空剪贴板记录",()=>{
     foreach(var item in history)item.Dispose();history.Clear();RefreshRecords();
    },130,4,156,42);
    Button(tools,"接收文件夹",LocalSendRuntime.OpenReceivedFolder,293,4,121,42);
   } finally {body.ResumeLayout(true);body.AutoScrollPosition=new Point(0,old);}
  }
  void DeleteRecord(TransferResult record,string path){
   if(LocalSendRuntime.RemoveRecord(record,path,LocalSendRuntime.ReceivedDirectory,full=>
    MessageBox.Show(this,"删除接收文件「"+Path.GetFileName(full)+"」及其记录？","删除接收文件",
     MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes))
    RefreshRecords();
  }
  void Preferences(){
   Heading("本机设置","返回",()=>Navigate(Screen.Nearby));
   Caption("外观");
   Segments(new[]{"跟随系统","浅色","深色"},settings.Theme=="dark"?2:settings.Theme=="light"?1:0,i=>{
    settings.Theme=new[]{"system","light","dark"}[i];settings.Save();Render();
   });
   Caption("运行方式");
   void Toggle(string label,bool value,Action<bool> change){
    var tile=Add(64,Bg);
    var toggle=new CheckBox{Text=label,ForeColor=Ink,Checked=value,BackColor=Bg};
    Place(tile,toggle,20,6,-15,52);
    toggle.CheckedChanged+=(_,_)=>Safe(()=>change(toggle.Checked));
   }
   Toggle("开机自动启动",ReadAutoStart(),WriteAutoStart);
   Toggle("关闭窗口时最小化到托盘",settings.CloseToTray,v=>{settings.CloseToTray=v;settings.Save();});
   Hint("Seesea "+typeof(ClientForm).Assembly.GetName().Version.ToString(3)+" · 接收文件保存在桌面「企鹅互联」文件夹。");
  }
 }

 internal sealed class Tile:Panel {
  internal Color Fill,End,Dashed;
  internal int Radius;
  internal Image Art;
  internal Tile(){DoubleBuffered=true;ResizeRedraw=true;}
  protected override void OnPaintBackground(PaintEventArgs e){
   var g=e.Graphics;g.Clear(BackColor);
   if(Width<3||Height<3)return;
   g.SmoothingMode=SmoothingMode.AntiAlias;
   using var path=RoundedAction.Shape(new Rectangle(1,1,Width-2,Height-2),Math.Min(Radius,Math.Min(Width-2,Height-2)/2));
   using Brush paint=End.IsEmpty?new SolidBrush(Fill):new LinearGradientBrush(ClientRectangle,Fill,End,18f);
   g.FillPath(paint,path);
   if(!Dashed.IsEmpty){using var pen=new Pen(Dashed,LogicalToDeviceUnits(2)){DashStyle=DashStyle.Dash};g.DrawPath(pen,path);}
   if(Art!=null){
    int h=Height*94/100,w=h*Art.Width/Art.Height;
    g.InterpolationMode=InterpolationMode.HighQualityBicubic;
    g.DrawImage(Art,Width-w-Math.Min(Width/10,LogicalToDeviceUnits(70)),Height-h-1,w,h);
   }
  }
 }
 internal sealed class Chip:Button {
  internal Color Fill;
  internal string Glyph;
  bool hover;
  internal Chip(){
   FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;Cursor=Cursors.Hand;
   SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.SupportsTransparentBackColor,true);
   BackColor=Color.Transparent;
   SetStyle(ControlStyles.Opaque,true);
  }
  // Paint the actual parent (including gradients) under the rounded corners.
  // Native button painting can leave the unfilled pixels black on redraw.
  // ButtonBase can skip the background pass. Composite in the pill's own buffer.
  void PaintUnderlay(PaintEventArgs e){
   e.Graphics.Clear(Parent?.BackColor ?? SystemColors.Control);
   if(Parent is not Tile)return;
   var saved=e.Graphics.Save();
   try{
    e.Graphics.TranslateTransform(-Left,-Top);
    using var parentArgs=new PaintEventArgs(e.Graphics,Bounds);
    InvokePaintBackground(Parent,parentArgs);
   }finally{e.Graphics.Restore(saved);}
  }
  protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hover=true;Invalidate();}
  protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=false;Invalidate();}
  protected override void OnPaint(PaintEventArgs e){
   PaintUnderlay(e);
   if(Width<3||Height<3)return;
   var g=e.Graphics;
   g.SmoothingMode=SmoothingMode.AntiAlias;
   using var path=RoundedAction.Shape(new Rectangle(1,1,Width-2,Height-2),Height/2-1);
   using var brush=new SolidBrush(Fill);
   g.FillPath(brush,path);
   if(hover){using var shade=new SolidBrush(Color.FromArgb(23,ForeColor));g.FillPath(shade,path);}
   var r=ClientRectangle;
   if(Glyph!=null){
    using var font=new Font("Segoe MDL2 Assets",13F);
    int offset=LogicalToDeviceUnits(37);
    TextRenderer.DrawText(g,Glyph,font,new Rectangle(LogicalToDeviceUnits(7),0,offset,Height),ForeColor,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
    r.X+=offset;r.Width-=offset;
   }
   TextRenderer.DrawText(g,Text,Font,r,ForeColor,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
   if(Focused && ShowFocusCues){
    using var pen=new Pen(ForeColor,LogicalToDeviceUnits(2));
    using var outline=RoundedAction.Shape(Rectangle.Inflate(ClientRectangle,-4,-4),Height/2-4);
    g.DrawPath(pen,outline);
   }
  }
 }
}
