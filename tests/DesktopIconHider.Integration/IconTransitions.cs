using System.Diagnostics; using System.Runtime.InteropServices; using System.Text; using DesktopIconHider;
internal static partial class Integration{
 [DllImport("user32.dll",EntryPoint="SendMessageW")] static extern nint PSend(nint h,uint m,nint a,nint b);
 [StructLayout(LayoutKind.Sequential)] struct PItem{public uint mask;public int i,s;public uint state,smask;public nint t;public int c,im;public nint lp;public int ind,g;public uint cc;public nint p1,p2;public int gr;}
 [DllImport("user32.dll",EntryPoint="SendMessageW")] static extern nint PSend(nint h,uint m,nint a,ref PItem b);
 sealed class PList:ListView{protected override CreateParams CreateParams{get{var p=base.CreateParams;p.Style=(p.Style&~0x3FFF)|0x2A40;p.ExStyle=0;return p;}}}
 private static void RunIconTransitions(StringBuilder o){
  using var host=new Form{FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,Bounds=new(100,100,600,404),BackColor=Color.Black};
  using var il=new ImageList{ImageSize=new(51,51),ColorDepth=ColorDepth.Depth32Bit};using var ib=new Bitmap(51,51);using(var g=Graphics.FromImage(ib))g.Clear(Color.White);il.Images.Add(ib);
  using var lv=new PList{View=View.LargeIcon,Dock=DockStyle.Fill,BorderStyle=BorderStyle.None,BackColor=Color.Black,ForeColor=Color.White,LargeImageList=il,Font=SystemFonts.IconTitleFont!};host.Controls.Add(lv);host.Show();
  if(!Native.IsWindowVisible(host.Handle)){host.Hide();host.Show();}
  string[] labels=["Alpha","Hydrus Capture Preset Exporter","Gamma","One Two Three Four Five Six Seven Eight","E","F","G","H"];foreach(var l in labels)lv.Items.Add(l,0);
  PSend(lv.Handle,0x1036,0,0x14896C30);PSend(lv.Handle,0x1035,0,(101<<16)|75);PSend(lv.Handle,0x1016,0,0);lv.Focus();Application.DoEvents();
  void Focus(int i,bool sel){var x=new PItem{state=0,smask=2};PSend(lv.Handle,0x102B,-1,ref x);x=new PItem{state=sel?3u:1u,smask=sel?3u:1u};PSend(lv.Handle,0x102B,i,ref x);Application.DoEvents();}
  Focus(0,false); var area=lv.RectangleToScreen(lv.ClientRectangle);
  using var backdrop=new IconCover(area,Color.SteelBlue);Check(backdrop.SetOpacity(255)&&backdrop.PlaceAfter(host.Handle),"backdrop");
  var layer=new WallpaperEngineLayer(backdrop.Handle,backdrop.Handle,Native.WindowProcess(backdrop.Handle),area);
  DesktopItems? prev=null; DesktopItems Read(){var n=new List<string?>();var b=DesktopItems.ReadBounds(lv.Handle,names:n);var (fo,wh)=DesktopItems.Fold(lv.Handle,b,n,prev);return prev=new(host.Handle,lv.Handle,area,Color.Empty,b,Live:Live?layer:null,Names:n.ToArray(),Focused:fo,FocusedWhole:wh,Selected:DesktopLayoutCache.SelectedOf(lv.Handle,b));}
  using var title=new IconLabel();
  foreach(bool isLive in new[]{true,false}){ Live=isLive; o.AppendLine($"===== live {Live}"); prev=null; var state=new PItem{state=0,smask=3};host.Activate();lv.Focus();Application.DoEvents();PSend(lv.Handle,0x102B,-1,ref state);Focus(0,false);o.AppendLine($"kb {lv.Focused}");
  if(!Live){backdrop.Hide();}
  ArtworkTile Solid(Size z,Color c,ArtworkTile? u)=>new(z,Enumerable.Repeat(c.ToArgb(),z.Width*z.Height).ToArray(),0,default,true,u);
  DesktopItems items=Read(); var art=DesktopArtwork.ForTest(items,i=>{var z=items.Items[i].Size;var pl=title.Arrange(z,51,labels[i])!.Value;return Solid(z,Color.Orange,pl.Whole?null:Solid(new(z.Width,z.Height+Math.Max(0,pl.FullLines-pl.Fit)*15),Color.Red,null));});
  using var cache=new DesktopLayoutCache();cache.Bind(lv.Handle);cache.Reading();
  using var effect=new FadeEffect(()=>host.Handle);var radius=FadeSettings.Radius(1,area.Size);
  void Put(DesktopItems d){Check(effect.Update(d,area,1),"update");effect.SetArtwork(art.TilesFor(d));}
  Put(items); if(!Live){foreach(var c in ReadOwnCovers(area)){}}
  Point? ptr=null; void Frame(){Check(effect.Apply(area,ptr,out _,radius,0,()=>ptr,0,200),"apply "+effect.Failure);Application.DoEvents();}
  void Run(int ms){var s=Stopwatch.StartNew();while(s.ElapsedMilliseconds<ms){Frame();Thread.Sleep(8);}}
  bool MaskedAt(Point p)=>ReadOwnCovers(area).Any(c=>c.Handle!=backdrop.Handle&&c.Alpha==255&&ContainsRegion(c,p));
  int Masked(DesktopItems d)=>d.Items.Count(r=>MaskedAt(new(r.X+r.Width/2,r.Y+30)));
  var bf=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
  uint Pix(Point p){var sf=typeof(FadeEffect).GetField("artworkSurface",bf)!.GetValue(effect);if(sf is null)return 0;nint bits=(nint)typeof(ArtworkSurface).GetField("pixels",bf)!.GetValue(sf)!;return (uint)Marshal.ReadInt32(bits,((p.Y-area.Y)*(area.Width-1)+p.X-area.X)*4);}
  Point At(Rectangle r,int dx,int dy)=>new(r.X+dx,r.Y+dy);
  Run(500);for(int w=0;w<30&&Masked(items)<8;w++)Run(100);/*new magnifier layers load slowly on a busy PC*/ o.AppendLine($"baseline cached {effect.CachedArtworkCount} masked {Masked(items)}/8");
  Check(Masked(items)==8&&effect.CachedArtworkCount==8,"Not every icon was cached and masked.");
  // A: click a long title. Explorer selects and unfolds it.
  ptr=At(items.Items[1],30,30);Run(400);int min=9;Focus(1,true);effect.SetSelection(new HashSet<Rectangle>{items.Items[1]});for(int i=0;i<4;i++){Frame();min=Math.Min(min,Masked(items));}
  o.AppendLine($"A. refresh due at once {cache.RefreshDue(Environment.TickCount64)}; before re-read folded tile pixel {Pix(At(items.Items[1],20,60)):X8}");
  var grown=Read();Put(grown);for(int i=0;i<6;i++){Frame();min=Math.Min(min,Masked(grown));}
  var strip=At(items.Items[1],37,95);var below=At(items.Items[2],37,10);
  o.AppendLine($"A. selected+focused whole {grown.FocusedWhole}, identity unchanged {grown.Items.SequenceEqual(items.Items)}, cached {effect.CachedArtworkCount}, least masked {min}, strip masked {MaskedAt(strip)}, unfolded tile {Pix(At(items.Items[1],20,60)):X8}, over the icon below {Pix(below):X8}");
  Check(min==8&&grown.Items.SequenceEqual(items.Items)&&grown.FocusedWhole.Height>grown.Focused.Height&&MaskedAt(strip)&&Pix(At(items.Items[1],20,60))==0xFFFF0000,"Unfolding a title exposed a native icon or its extra lines.");
  // B: click empty wallpaper: selection goes, focus and unfolding stay
  var clear=new PItem{state=0,smask=2};PSend(lv.Handle,0x102B,-1,ref clear);effect.SetSelection(new HashSet<Rectangle>());ptr=null;Run(400);
  o.AppendLine($"B. deselected, still focused: body {MaskedAt(At(items.Items[1],37,30))} strip {MaskedAt(strip)} pixels {Pix(At(items.Items[1],20,60)):X8}/{Pix(below):X8}");
  Check(MaskedAt(At(items.Items[1],37,30))&&MaskedAt(strip)&&Pix(below)==0,"A focused icon left its extra title lines behind.");
  // C: hover while the strip comes and goes
  Focus(0,false);Put(Read());ptr=At(items.Items[1],30,30);Run(700);uint steady=Pix(At(items.Items[1],20,20))>>24,low=255;Focus(1,false);Put(Read());for(int i=0;i<15;i++){Frame();low=Math.Min(low,Pix(At(items.Items[1],20,20))>>24);Thread.Sleep(5);}Focus(0,false);Put(Read());for(int i=0;i<15;i++){Frame();low=Math.Min(low,Pix(At(items.Items[1],20,20))>>24);Thread.Sleep(5);}
  o.AppendLine($"C. hovered icon alpha {steady}, lowest while its strip appears and goes {low}");
  Check(steady>0&&low==steady,"The hovered icon dimmed when its title unfolded.");
  // D: another icon moves outward; picture follows in one frame
  var moved=items.Items.ToArray();moved[7]=new(moved[7].X+200,moved[7].Y,75,73);var md=items with{Items=moved};min=9;low=255;Put(md);for(int i=0;i<10;i++){Frame();min=Math.Min(min,Masked(md));low=Math.Min(low,Pix(At(items.Items[1],20,20))>>24);}
  o.AppendLine($"D. icon 7 moved outward: cached {effect.CachedArtworkCount}, least masked {min}, hovered icon lowest {low}, old place masked {MaskedAt(At(items.Items[7],37,30))}"); Put(items);Run(200);
  Check(effect.CachedArtworkCount==8&&min==8&&low==steady,"Moving one icon disturbed the others.");
  // E: handover to Explorer and back
  min=9;effect.SetNative(new HashSet<Rectangle>{items.Items[4]});Frame();bool open=!MaskedAt(At(items.Items[4],37,30));uint gone=Pix(At(items.Items[4],20,20));for(int i=0;i<6;i++){Frame();min=Math.Min(min,Masked(items));}effect.SetNative(new HashSet<Rectangle>());Frame();
  o.AppendLine($"E. native target open {open}, its picture {gone:X8}, others masked {min}/7, back in one frame {MaskedAt(At(items.Items[4],37,30))} picture {Pix(At(items.Items[4],20,20)):X8}");
  Check(open&&gone==0&&min==7&&MaskedAt(At(items.Items[4],37,30)),"Explorer did not get exactly one icon.");
  // F: covered and back
  ptr=null;Run(300);Check(effect.MaskAll(),"maskall");Thread.Sleep(150);min=Masked(items);for(int i=0;i<12;i++){Frame();min=Math.Min(min,Masked(items));Thread.Sleep(4);}o.AppendLine($"F. covering window and return: least masked {min}/8"); Check(min==8,"Icons were exposed after a covering window.");
  // G: truly covered while frames still run
  if(Live){var top=new FixtureWindow(area,Color.Black);top.Show();for(int i=0;i<20;i++){Frame();Thread.Sleep(8);}int during=Masked(items);top.Hide();top.Dispose();min=9;for(int i=0;i<25;i++){Frame();min=Math.Min(min,Masked(items));Thread.Sleep(4);}o.AppendLine($"G. opaque window seen by the filter: masked during {during}, least after {min}"); Check(during==8&&min==8,"An opaque window dropped the masks.");}
  effect.Dispose(); o.AppendLine($"PASS: icon transitions, live wallpaper {Live}."); }
 }
 static bool Live;
}
