// SPDX-License-Identifier: LGPL-2.1-or-later
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Penguin.ClipboardSync {
 // Drawn locally so the single-file exe carries no external image/icon assets.
 internal static class PenguinArt {
  [DllImport("user32.dll",SetLastError=true)] static extern bool DestroyIcon(IntPtr handle);

  internal static Bitmap Render(int size){
   var bitmap=new Bitmap(Math.Max(8,size),Math.Max(8,size));
   using(var graphics=Graphics.FromImage(bitmap)){
    graphics.SmoothingMode=SmoothingMode.AntiAlias;
    graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;
    graphics.Clear(Color.Transparent);
    float s=bitmap.Width;
    Color ink=Color.FromArgb(30,43,54),belly=Color.FromArgb(247,250,252),beak=Color.FromArgb(245,166,35),scarf=Color.FromArgb(42,111,107);
    using(var body=new SolidBrush(ink)){
     graphics.FillEllipse(body,s*0.13f,s*0.23f,s*0.74f,s*0.68f);
     graphics.FillEllipse(body,s*0.25f,s*0.04f,s*0.50f,s*0.44f);
     // Flippers.
     using(var path=new GraphicsPath()){
      path.AddBezier(s*0.15f,s*0.38f,s*0.02f,s*0.52f,s*0.03f,s*0.74f,s*0.12f,s*0.86f);
      path.AddBezier(s*0.12f,s*0.86f,s*0.22f,s*0.74f,s*0.22f,s*0.56f,s*0.19f,s*0.44f);
      path.CloseFigure();
      graphics.FillPath(body,path);
     }
     using(var path=new GraphicsPath()){
      path.AddBezier(s*0.85f,s*0.38f,s*0.98f,s*0.52f,s*0.97f,s*0.74f,s*0.88f,s*0.86f);
      path.AddBezier(s*0.88f,s*0.86f,s*0.78f,s*0.74f,s*0.78f,s*0.56f,s*0.81f,s*0.44f);
      path.CloseFigure();
      graphics.FillPath(body,path);
     }
    }
    using(var cream=new SolidBrush(belly))graphics.FillEllipse(cream,s*0.26f,s*0.40f,s*0.48f,s*0.46f);
    // Eyes.
    using(var white=new SolidBrush(Color.White)){
     graphics.FillEllipse(white,s*0.315f,s*0.185f,s*0.145f,s*0.175f);
     graphics.FillEllipse(white,s*0.540f,s*0.185f,s*0.145f,s*0.175f);
    }
    using(var pupil=new SolidBrush(Color.FromArgb(20,28,36))){
     graphics.FillEllipse(pupil,s*0.360f,s*0.245f,s*0.058f,s*0.075f);
     graphics.FillEllipse(pupil,s*0.585f,s*0.245f,s*0.058f,s*0.075f);
    }
    using(var glint=new SolidBrush(Color.FromArgb(230,255,255,255))){
     graphics.FillEllipse(glint,s*0.372f,s*0.258f,s*0.020f,s*0.026f);
     graphics.FillEllipse(glint,s*0.597f,s*0.258f,s*0.020f,s*0.026f);
    }
    // Beak.
    PointF[] beakPoints={new PointF(s*0.44f,s*0.355f),new PointF(s*0.56f,s*0.355f),new PointF(s*0.50f,s*0.445f)};
    using(var beakBrush=new SolidBrush(beak))graphics.FillPolygon(beakBrush,beakPoints);
    // Brand scarf keeps the tray icon recognisable next to the app accent colour.
    using(var scarfBrush=new SolidBrush(scarf)){
     using(var band=new GraphicsPath()){
      band.AddRectangle(new RectangleF(s*0.235f,s*0.455f,s*0.53f,s*0.075f));
      graphics.FillPath(scarfBrush,band);
     }
     graphics.FillEllipse(scarfBrush,s*0.62f,s*0.500f,s*0.10f,s*0.15f);
     graphics.FillEllipse(scarfBrush,s*0.66f,s*0.585f,s*0.11f,s*0.13f);
    }
    using(var feet=new SolidBrush(beak)){
     graphics.FillEllipse(feet,s*0.245f,s*0.865f,s*0.20f,s*0.085f);
     graphics.FillEllipse(feet,s*0.555f,s*0.865f,s*0.20f,s*0.085f);
    }
   }
   return bitmap;
  }


  static Bitmap mascotArtwork;
  static bool mascotLoaded;

  // The bundled Adelie artwork is the app's original mascot character; the painted fallback
  // stays for builds that strip the embedded resource.
  internal static Bitmap RenderMascot(int size){
   var artwork=LoadMascot();
   if(artwork==null)return Render(size);
   var bitmap=new Bitmap(Math.Max(8,size),Math.Max(8,size));
   using(var graphics=Graphics.FromImage(bitmap)){
    graphics.SmoothingMode=SmoothingMode.AntiAlias;
    graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;
    graphics.Clear(Color.Transparent);
    float scale=Math.Min((float)bitmap.Width/artwork.Width,(float)bitmap.Height/artwork.Height);
    int width=Math.Max(1,(int)Math.Round(artwork.Width*scale));
    int height=Math.Max(1,(int)Math.Round(artwork.Height*scale));
    graphics.DrawImage(artwork,new Rectangle((bitmap.Width-width)/2,(bitmap.Height-height)/2,width,height));
   }
   return bitmap;
  }

  static Bitmap LoadMascot(){
   if(mascotLoaded)return mascotArtwork;
   mascotLoaded=true;
   try{
    using var stream=typeof(PenguinArt).Assembly.GetManifestResourceStream("AdeliePenguin.png");
    if(stream==null)return null;
    using var image=Image.FromStream(stream);
    mascotArtwork=new Bitmap(image);
   }catch{mascotArtwork=null;}
   return mascotArtwork;
  }

  internal static Icon CreateIcon(int size){
   using var bitmap=RenderMascot(size);
   IntPtr handle=bitmap.GetHicon();
   try{
    using var temporary=Icon.FromHandle(handle);
    return (Icon)temporary.Clone();
   }finally{DestroyIcon(handle);}
  }
 }

 // Empty-state illustration + copy, painted rather than shipped as a bitmap.
 internal sealed class EmptyState : Control {
  internal string Title {get;set;}=""; internal string Subtitle {get;set;}="";
  Color surface=Color.White,text=Color.FromArgb(22,35,43),muted=Color.FromArgb(108,122,130),accent=Color.FromArgb(42,111,107);
  internal EmptyState(){SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);Height=150;Dock=DockStyle.Top;Margin=new Padding(0);}
  internal void ApplyPalette(Color background,Color foreground,Color mutedForeground,Color emphasis){
   surface=background;text=foreground;muted=mutedForeground;accent=emphasis;BackColor=background;Invalidate();
  }
  protected override void OnPaint(PaintEventArgs e){
   base.OnPaint(e);
   var graphics=e.Graphics;graphics.SmoothingMode=SmoothingMode.AntiAlias;graphics.Clear(surface);
   if(Height<108){
    if(string.IsNullOrEmpty(Title))return;
    if(Height<52){
     using var tinyFont=new Font(Font.FontFamily,9.5F);
     TextRenderer.DrawText(graphics,Title,tinyFont,ClientRectangle,muted,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
     return;
    }
    int icon=Math.Min(36,Height-12);
    using(var small=PenguinArt.RenderMascot(icon))graphics.DrawImage(small,new Rectangle(12,(Height-icon)/2,icon,icon));
    using var compactFont=new Font(Font.FontFamily,10F,FontStyle.Bold);
    TextRenderer.DrawText(graphics,Title,compactFont,new Rectangle(12+icon+10,0,Width-icon-34,Height),text,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
    return;
   }
   int illustration=Math.Min(64,Math.Max(40,Height/3));
   int top=Math.Max(6,(Height-(illustration+12+22+(Subtitle.Length>0?18:0)))/2);
   if(surface.GetBrightness()<0.5){using var disc=new SolidBrush(Color.FromArgb(238,244,246));graphics.FillEllipse(disc,new Rectangle((Width-illustration)/2-7,top-5,illustration+14,illustration+14));}
   using(var bitmap=PenguinArt.RenderMascot(illustration))graphics.DrawImage(bitmap,new Rectangle((Width-illustration)/2,top,illustration,illustration));
   int y=top+illustration+8;
   if(!string.IsNullOrEmpty(Title)){
    using var titleFont=new Font(Font.FontFamily,11F,FontStyle.Bold);
    TextRenderer.DrawText(graphics,Title,titleFont,new Rectangle(8,y,Width-16,24),text,TextFormatFlags.HorizontalCenter|TextFormatFlags.Top|TextFormatFlags.EndEllipsis);
    y+=24;
   }
   if(!string.IsNullOrEmpty(Subtitle)){
    using var hintFont=new Font(Font.FontFamily,9.5F);
    TextRenderer.DrawText(graphics,Subtitle,hintFont,new Rectangle(8,y,Width-16,Math.Max(20,Height-y)),muted,TextFormatFlags.HorizontalCenter|TextFormatFlags.Top|TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis);
   }
   if(Title.Length==0&&Subtitle.Length==0){
    using var accentPen=new Pen(accent,1);
    graphics.DrawLine(accentPen,Width/2-16,Height-4,Width/2+16,Height-4);
   }
  }
 }
}
