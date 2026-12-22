#if NATIVE_TASKBAR_FADE
using System.Diagnostics; using System.Runtime.InteropServices; using System.Text; using DesktopIconHider;
// Taskbar fade against a simulated bar (--taskbar-states), against real windows
// that lose, slide and hide (--taskbar-windows), and window coverage (--taskbar-coverage).
internal static partial class Integration
{
 static partial class TaskbarSim {
 static StringBuilder R=new(); static void L(string s)=>R.AppendLine(s);
 const uint NA=0x10,NM=2,NS=1,NZ=4;
 sealed class Win: NativeWindow { public Win(string t,Rectangle r,int ex){CreateHandle(new CreateParams{Caption=t,Style=unchecked((int)0x90000000),ExStyle=ex,X=r.X,Y=r.Y,Width=r.Width,Height=r.Height});}
  protected override void WndProc(ref Message m){ if(m.Msg==0xF||m.Msg==0x317||m.Msg==0x318){ nint dc=m.Msg==0xF?Native.BeginPaint(m.HWnd,out var ps):m.WParam; Native.PaintStruct p=default; using(var g=Graphics.FromHdc(dc)){ Native.TryGetWindowBounds(m.HWnd,out var b); for(int x=0;x<b.Width;x+=8){using var br=new SolidBrush(Color.FromArgb((x/8*3+Shift)%255,(x/8*7+Shift)%255,x>=752?Clock:120)); g.FillRectangle(br,x,0,8,b.Height);} } if(m.Msg==0xF)Native.EndPaint(m.HWnd,in p); return;} base.WndProc(ref m);} }
 static volatile int Shift=0; static volatile int Clock=120; // the last 48 pixels stand in for the clock
 static double worst; static void Pump(int ms){var s=Stopwatch.StartNew(); do{ long a=Stopwatch.GetTimestamp(); Application.DoEvents(); worst=Math.Max(worst,(Stopwatch.GetTimestamp()-a)*1000.0/Stopwatch.Frequency); Thread.Sleep(1);}while(s.ElapsedMilliseconds<ms);}
 static TaskbarSnapshot Snap(nint bar,Rectangle dock){ using var p=Process.GetCurrentProcess(); var d=new TaskbarDisplay(1,new(0,0,dock.Width,dock.Bottom),new(0,0,dock.Width,dock.Bottom),true);
  return new(new TaskbarWindow(bar,p.Id,p.StartTime.ToUniversalTime().Ticks,p.SessionId,96),dock with{Y=dock.Bottom-2},dock,0x88,1,[d],false); }
 static string Dir=".";

 sealed class Mem(TaskbarSnapshot s): ITaskbarShell { public TaskbarSnapshot S=s; public byte A=255; public bool Gone,StripOk=true,Front=true; public int Sets,Raises; public Strip? Art; public Grad? Sides; public bool GradientOk=true;
  public TaskbarSnapshot? Read()=>Gone?null:S; public bool SetAutoHide(TaskbarWindow w,uint x)=>true; public bool SetWorkArea(Rectangle r){ S=S with{Displays=[.. S.Displays.Select(d=>d.Primary?d with{Work=r}:d)]}; return true; }
  bool Is(TaskbarWindow w)=>w.Handle==S.Window.Handle;
  public bool SetLayered(TaskbarWindow w,int e,bool on){ if(!Is(w)||e!=S.ExtendedStyle)return false; Sets++; S=S with{ExtendedStyle=on?e|0x80000:e&~0x80000}; return true;}
  public bool SetAlpha(TaskbarWindow w,byte a){ if(!Is(w)||(S.ExtendedStyle&0x80000)==0)return false; Sets++; A=a; Seen.Note(this); return true;}
  public readonly Eye Seen=new();
  public bool ReadAlpha(TaskbarWindow w,out byte a){a=A;return Is(w)&&(S.ExtendedStyle&0x80000)!=0;}
  public bool EnsureDocked(TaskbarWindow w,Rectangle d){ if(!Is(w))return false; if(S.Original!=d){Sets++;S=S with{Original=d};} return true;}
  public void RestorePosition(TaskbarWindow w,Rectangle o, bool wait = true){ if(Is(w)&&S.Original!=o){Sets++;S=S with{Original=o};} }
  public BarStatus? Observe(TaskbarWindow w)=>Is(w)?new(S.Original,S.ExtendedStyle,(S.ExtendedStyle&0x80000)!=0?A:null,Front):null;
  public void Raise(TaskbarWindow w){Raises++;Front=true;} public ITaskbarStrip? OpenStrip(TaskbarSnapshot x)=>Art=new Strip(this); public ITaskbarGradient? OpenGradient(TaskbarSnapshot x)=>Sides=new Grad(this); }
 sealed class Grad(Mem m): ITaskbarGradient { public bool Shown,Dead; public bool Ready=>true; public bool Update(TaskbarFadeMap? f){ Shown=f is not null&&f.Peak!=0&&m.GradientOk; return m.GradientOk; } public void Hide()=>Shown=false; public void Dispose(){Shown=false;Dead=true;} }
 sealed class Strip(Mem m): ITaskbarStrip { public bool Shown; public byte[] Columns=[]; public bool HasArtwork=>true; public string Refusal=>"behind TestPopup"; public void Warm(long n,bool o,bool d){}
  public bool Present(ReadOnlySpan<float> o,long n){ if(m.StripOk){Shown=true;Columns=Array.ConvertAll(o.ToArray(),v=>(byte)MathF.Round(v));m.Seen.Note(m);} return m.StripOk; } public void Hide(){ if(!Shown)return; Shown=false; m.Seen.Note(m); } public void Dispose()=>Shown=false; }

 static void Ctl(){ int n=0; var dock=new Rectangle(0,2120,3840,40); var hid=dock with{Y=2158}; TaskbarSnapshot Base()=>Snap(1000,dock);
  var near=new TaskbarInput(new Point(300,2119),false,false); var idle=new TaskbarInput(null,false,false); var full=new TaskbarInput(null,false,true);
  void Run(string name,Func<Mem,TaskbarFadeController,Action<TaskbarInput>,string,bool> body){ var m=new Mem(Base()); string j=Path.Combine(Dir,$"c{n++}.json"); File.Delete(j); var inp=idle; using var c=new TaskbarFadeController(m,j,"--taskbar-sim-guard",_=>inp); c.Configure(new(1,CacheIconArtwork:true,LocalTaskbarFade:true,IdleFadeMilliseconds:0)); c.Toggle(true); Pump(500); bool ok=body(m,c,i=>inp=i,j); L($"{(ok?"PASS":"FAIL")} {name} | {c.Status} active={c.Active} waiting={c.Suspended} alpha={m.A} strip={m.Art?.Shown} layered={(m.S.ExtendedStyle&0x80000)!=0} y={m.S.Original.Y} journal={File.Exists(j)}"); c.Toggle(false); if((m.S.ExtendedStyle&0x80000)!=0&&!m.Gone||File.Exists(j)&&!m.Gone)L("   FAIL left behind"); }
  bool Lit(Mem m)=>m.S.Original==dock&&m.Front&&(m.A==1&&m.Art!.Shown||m.A>1&&!m.Art!.Shown);
  Run("reveal/hide x5",(m,c,set,j)=>{ for(int i=0;i<5;i++){ set(near); Pump(350); if(!Lit(m)||m.A!=1)return false; set(idle); Pump(350); if(m.A!=0||m.Art!.Shown)return false;} return true; });
  Run("the bar below the strip is invisible until the pointer is close",(m,c,set,j)=>{ set(new(new Point(300,2000),false,false)); Pump(400); bool far=m.A==0&&m.Art!.Shown; set(near); Pump(100); bool close=m.A==1&&m.Art!.Shown; set(new(new Point(300,2000),false,false)); Pump(100); return far&&close&&m.A==0&&m.Art!.Shown; });
  Run("strip refuses: native brightness, never 1",(m,c,set,j)=>{ m.StripOk=false; set(near); Pump(500); bool a=m.A==255; m.StripOk=true; Pump(300); return a&&m.A==1&&m.Art!.Shown; });
  Run("bar behind desktop after Win+D",(m,c,set,j)=>{ set(full); Pump(300); if(m.A!=0||m.S.Original!=hid)return false; int before=m.Sets; m.Front=false; Pump(400); if(m.Raises!=0||m.Sets!=before)return false; set(near); Pump(500); return m.Raises>0&&Lit(m); });
  Run("Start over fullscreen",(m,c,set,j)=>{ set(full); Pump(200); set(full with{Hold=true}); Pump(200); bool a=m.A==255; set(full); Pump(200); return a&&m.A==0&&m.S.Original==hid; });
  Run("HMONITOR renumbered",(m,c,set,j)=>{ m.S=m.S with{Displays=[m.S.Displays[0] with{Handle=2}]}; set(near); Pump(3000); return Lit(m)&&!c.Suspended; });
  Run("resolution changes and returns",(m,c,set,j)=>{ var old=m.S.Displays; m.S=m.S with{Displays=[old[0] with{Bounds=new(0,0,1920,1080),Work=new(0,0,1920,1080)}]}; c.Recheck(); Pump(1200); bool w=c.Suspended&&(m.S.ExtendedStyle&0x80000)==0; m.S=m.S with{Displays=old}; c.Recheck(); set(near); Pump(1200); return w&&Lit(m); });
  Run("Explorer restarted",(m,c,set,j)=>{ m.Gone=true; m.S=Base() with{Window=m.S.Window with{Handle=1005,StartedUtc=5}}; m.A=255; Pump(1500); bool w=c.Suspended; m.Gone=false; c.Recheck(); set(near); Pump(1200); return w&&Lit(m); });
  Run("full read null for 2 s, bar alive",(m,c,set,j)=>{ set(near); Pump(300); m.Gone=true; c.Recheck(); Pump(2500); m.Gone=false; Pump(3500); return Lit(m); });
  Run("alpha/style reset 10x in 5 s",(m,c,set,j)=>{ set(near); Pump(300); for(int i=0;i<10;i++){ if(i%2==0)m.A=77; else m.S=m.S with{ExtendedStyle=m.S.ExtendedStyle&~0x80000}; Pump(500);} return Lit(m)&&!c.Suspended; });
  Run("focus elsewhere on desktop does not hold",(m,c,set,j)=>{ c.Configure(new(1,CacheIconArtwork:true,LocalTaskbarFade:true,IdleFadeMilliseconds:2300)); set(new(new Point(100,300),false,false,FocusedIdle:60000)); Pump(400); return m.A==0; });
  Run("click does not blink",(m,c,set,j)=>{ set(near); Pump(500); set(near with{Hold=true}); Pump(100); if(m.A!=255)return false; set(near); byte low=255; for(int i=0;i<30;i++){Pump(8); if(m.A!=1&&m.A<low)low=m.A;} return low==255&&m.A==1; });
  Run("live gradient fails, then returns",(m,c,set,j)=>{ c.Configure(new(1,LocalTaskbarFade:true,IdleFadeMilliseconds:0)); set(near); Pump(400); if(m.A!=255||!m.Sides!.Shown)return false; m.GradientOk=false; Pump(300); bool even=m.A==255&&!m.Sides!.Shown&&!c.Suspended; m.GradientOk=true; Pump(1500); bool back=m.Sides!.Shown; set(near with{Hold=true}); Pump(200); return even&&back&&m.A==255&&!m.Sides!.Shown; });
  Run("auto-hide off keeps its lease",(m,c,set,j)=>{ c.Toggle(false); var b=Base(); var d=b.Displays[0]; m.S=b with{Original=dock,AppBarState=0,Displays=[d with{Work=new(0,0,3840,2120)}]}; m.A=255; int lost=0; c.Toggle(true); Pump(700); bool leased=!c.Suspended&&m.S.Primary.Work==d.Bounds; c.StatusChanged+=()=>{ if(c.Suspended)lost++; }; Pump(5500); bool kept=lost==0; c.Toggle(false); return leased&&kept&&m.S.Primary.Work.Height==2120&&m.A==255&&(m.S.ExtendedStyle&0x80000)==0; });
  // Another program reserves space on the second display: only a new lease is needed.
  Run("work area of display 2 changes",(m,c,set,j)=>{
    c.Toggle(false);
    var second=new TaskbarDisplay(9,new(3840,486,2560,1440),new(3840,486,2560,1440),false);
    m.S=Base() with{Displays=[Base().Displays[0],second]}; m.A=255;
    c.Toggle(true); Pump(500);
    worst=0;
    m.S=m.S with{Displays=[m.S.Displays[0],second with{Work=new(3840,526,2560,1400)}]};
    c.Recheck(); set(near); Pump(1500);
    L($"   longest UI tick {worst:F0} ms");
    return Lit(m)&&!c.Suspended&&worst<200; });
  // A side bar docks on the primary display: let go of the taskbar at once.
  Run("side bar appears on the primary display",(m,c,set,j)=>{
    worst=0;
    m.S=m.S with{Displays=[m.S.Displays[0] with{Work=new(60,0,3780,2160)}]};
    c.Recheck(); Pump(1500);
    bool released=(m.S.ExtendedStyle&0x80000)==0&&!File.Exists(j)&&m.S.Primary.Work.X==60;
    L($"   released {released}, longest UI tick {worst:F0} ms");
    return released&&worst<200; });
  Run("damaged recovery record",(m,c,set,j)=>{ c.Toggle(false); File.WriteAllText(j,"{"); File.SetLastWriteTimeUtc(j,DateTime.UtcNow.AddMinutes(-1)); c.Toggle(true); set(near); Pump(1200); return Lit(m)&&!c.Suspended; });
  var rnd=new Random(5); Run("1000 random events then calm",(m,c,set,j)=>{ var inputs=new[]{near,idle,full,near with{Hold=true},near with{OverApp=true},full with{Hold=true}}; for(int i=0;i<1000;i++){ switch(rnd.Next(9)){ case 0:m.A=(byte)rnd.Next(256);break; case 1:m.S=m.S with{ExtendedStyle=m.S.ExtendedStyle^0x80000};break; case 2:m.Front=false;break; case 3:m.S=m.S with{Original=hid with{Y=2120+rnd.Next(41)}};break; case 4:m.StripOk=!m.StripOk;break; case 5:m.Gone=rnd.Next(4)==0;break; case 6: if(rnd.Next(10)==0){m.S=Base() with{Window=m.S.Window with{Handle=2000+i}};m.A=255;} break; case 7:m.S=m.S with{ExtendedStyle=m.S.ExtendedStyle^8};break; default:set(inputs[rnd.Next(inputs.Length)]);break;} Pump(rnd.Next(12)); } m.Gone=false; m.StripOk=true; set(near); Pump(6500); bool a=Lit(m)&&!c.Suspended; set(idle); Pump(400); return a&&m.A==0; });
 }

 sealed class Live(nint bar,nint desk,TaskbarSnapshot b): ITaskbarShell { const uint F=NS|NA|4|0x200|0x400; public TaskbarArtworkCache? Art;
  [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern nint Swl(nint h,int i,nint v);
  public TaskbarSnapshot? Read(){ Thread.Sleep(12); Native.TryGetWindowBounds(bar,out var r); return b with{Original=r,ExtendedStyle=Native.GetWindowLong(bar,-20)}; }
  public bool SetAutoHide(TaskbarWindow w,uint s)=>true; public bool SetWorkArea(Rectangle r)=>true;
  public bool SetLayered(TaskbarWindow w,int e,bool on){ int c=Native.GetWindowLong(bar,-20); if(c!=e)return false; Swl(bar,-20,on?c|0x80000:c&~0x80000); return true;}
  public bool SetAlpha(TaskbarWindow w,byte a)=>Native.SetLayeredWindowAttributes(bar,0,a,2); public bool ReadAlpha(TaskbarWindow w,out byte a)=>Native.GetLayeredWindowAttributes(bar,out _,out a,out uint f)&&f==2;
  public bool EnsureDocked(TaskbarWindow w,Rectangle d){ if(!Native.TryGetWindowBounds(bar,out var a))return false; if(a==d)return true; Native.SetWindowPos(bar,0,d.X,d.Y,0,0,F|0x4000); return Native.TryGetWindowBounds(bar,out a)&&a==d; }
  public void RestorePosition(TaskbarWindow w,Rectangle o, bool wait = true)=>Native.SetWindowPos(bar,0,o.X,o.Y,0,0,F);
  public BarStatus? Observe(TaskbarWindow w){ if(!Native.TryGetWindowBounds(bar,out var r))return null; int s=Native.GetWindowLong(bar,-20); return new(r,s,ReadAlpha(w,out byte a)?a:null,(s&8)!=0&&(!WindowStack.Topmost(desk)||WindowStack.IsAbove(bar,desk))); }
  public void Raise(TaskbarWindow w)=>WindowStack.Raise(bar); public ITaskbarStrip? OpenStrip(TaskbarSnapshot s)=>Art=new TaskbarArtworkCache(s); }
 [DllImport("user32.dll")] static extern bool InvalidateRect(nint w,nint r,bool erase);
 static int StripPixel(TaskbarArtworkCache art)=>((ArtworkTile?)typeof(TaskbarArtworkCache).GetField("current",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.GetValue(art))?.Pixels[790]??0;
 static void Real(){ var dock=new Rectangle(0,560,800,40); nint bar=0,tip=0; var q=new System.Collections.Concurrent.ConcurrentQueue<Action>(); bool quit=false; var desk=new Win("desk",new(0,0,800,600),0);
  var t=new Thread(()=>{ var b=new Win("bar",dock with{Y=598},0x88); var p=new Win("tip",new(0,0,20,20),0x88); Native.ShowWindow(p.Handle,0); tip=p.Handle; bar=b.Handle; while(!quit){Application.DoEvents(); while(q.TryDequeue(out var a))a(); Thread.Sleep(1);} b.DestroyHandle(); p.DestroyHandle(); }); t.SetApartmentState(ApartmentState.STA); t.Start(); while(bar==0)Thread.Sleep(1);
  var sh=new Live(bar,desk.Handle,Snap(bar,dock)); string j=Path.Combine(Dir,"real.json"); File.Delete(j); var near=new TaskbarInput(new Point(300,559),false,false); var idle=new TaskbarInput(null,false,false); var inp=idle;
  using var c=new TaskbarFadeController(sh,j,"--taskbar-sim-guard",_=>inp); c.Configure(new(1,CacheIconArtwork:true,LocalTaskbarFade:true,IdleFadeMilliseconds:0)); c.Toggle(true); Pump(1500); L($"leased: {c.Status}, artwork {c.HasCachedArtwork}");
  bool Lit(){ sh.ReadAlpha(default,out byte a); Native.TryGetWindowBounds(bar,out var r); return r==dock&&(a==1?WindowStack.Covers(bar,sh.Art!.Handle,dock):a>200)&&WindowStack.IsAbove(bar,desk.Handle); }
  bool Strip(){ sh.ReadAlpha(default,out byte a); return a==1&&Lit(); } bool Seen(){ sh.ReadAlpha(default,out byte a); return a==1&&WindowStack.Covers(bar,sh.Art!.Handle,dock)&&WindowStack.IsAbove(bar,desk.Handle); }
  int bad=0; for(int i=0;i<30;i++){ inp=near; Pump(280); if(!Strip())bad++; inp=idle; Pump(260); sh.ReadAlpha(default,out byte a); if(a!=0||Native.IsWindowVisible(sh.Art!.Handle))bad++; } L($"{(bad==0?"PASS":"FAIL")} 30 reveal/hide cycles, wrong {bad}");
  void Slide(int busy){ for(int i=1;i<=12;i++){ Native.SetWindowPos(bar,0,0,560+38*i/12,0,0,NS|NA|NZ); Thread.Sleep(busy); if(busy<16)Application.DoEvents(); } }
  var ev=new (string n,Action a)[]{ ("auto-hide slide 180 ms",()=>q.Enqueue(()=>Slide(15))), ("slide without pumping 240 ms",()=>q.Enqueue(()=>Slide(20))), ("Win+D: bar loses topmost, desktop raised",()=>{ q.Enqueue(()=>Native.SetWindowPos(bar,-2,0,0,0,0,NA|NM|NS)); Pump(1); Thread.Sleep(20); Native.SetWindowPos(desk.Handle,0,0,0,0,0,NA|NM|NS); }), ("bar re-raised above strip",()=>q.Enqueue(()=>Native.SetWindowPos(bar,-1,0,0,0,0,NA|NM|NS))), ("strip hidden by someone",()=>Native.ShowWindow(sh.Art!.Handle,0)), ("strip minimized",()=>Native.ShowWindow(sh.Art!.Handle,6)), ("strip moved",()=>Native.SetWindowPos(sh.Art!.Handle,0,900,900,0,0,NA|NS|NZ)), ("layered bit cleared",()=>q.Enqueue(()=>sh.SetLayered(default,Native.GetWindowLong(bar,-20),false))), ("alpha 77",()=>sh.SetAlpha(default,77)), ("explorer hangs 600 ms, bar undocked",()=>q.Enqueue(()=>{Native.SetWindowPos(bar,0,0,598,0,0,NS|NA|NZ);Thread.Sleep(600);})) };
  foreach(var (n,a) in ev){ inp=near; Pump(500); bool pre=Strip(); worst=0; var s=Stopwatch.StartNew(); a(); long first=-1,good=-1,unseen=0,lt=0; while(s.ElapsedMilliseconds<2500){ Pump(2); bool l=Strip(); long tn=s.ElapsedMilliseconds; if(!Seen())unseen+=tn-lt; lt=tn; if(!l&&first<0)first=s.ElapsedMilliseconds; if(!l)good=-1; else if(good<0)good=s.ElapsedMilliseconds; } L($"{(pre&&good>=0?"PASS":"FAIL")} {n}: pre={pre} broken at {first} ms, strip correct for good from {good} ms; fade picture wrong for {unseen} ms in total; longest UI tick {worst:F0} ms; {c.Status}"); }
  inp=near; int lose=0; c.StatusChanged+=()=>{ if(c.Suspended)lose++; }; for(int i=0;i<10;i++){ q.Enqueue(()=>Slide(15)); Pump(700);} Pump(500); L($"{(Strip()&&lose==0?"PASS":"FAIL")} slide every 700 ms for 7 s: leases lost {lose}, {c.Status}");
  Popups(sh,bar,tip,q,()=>inp=near,()=>inp=idle,Strip);
  // The clock and the buttons change while the bar is hidden.
  inp=idle; Pump(400); Clock=200; q.Enqueue(()=>InvalidateRect(bar,0,true)); Pump(200); inp=near;
  var seen=Stopwatch.StartNew(); long fresh=-1;
  while(seen.ElapsedMilliseconds<4000&&fresh<0){ Pump(5); if((StripPixel(sh.Art!)&255)==200)fresh=seen.ElapsedMilliseconds; }
  L($"{(fresh is >=0 and <1500?"PASS":"FAIL")} changed clock is shown after {fresh} ms");
  // A lost picture comes back while the bar is hidden, and an old one stays until then.
  inp=idle; Pump(500); byte Bright(){ sh.ReadAlpha(default,out byte a); return a; }
  bool gone=false; byte lit=0; long back=-1; c.Configure(new(1,LocalTaskbarFade:true,IdleFadeMilliseconds:0)); Pump(60); gone=!c.HasCachedArtwork; c.Configure(new(1,CacheIconArtwork:true,LocalTaskbarFade:true,IdleFadeMilliseconds:0));
  var lost=Stopwatch.StartNew(); while(lost.ElapsedMilliseconds<3000&&back<0){ Pump(5); lit=Math.Max(lit,Bright()); if(c.HasCachedArtwork)back=lost.ElapsedMilliseconds; }
  L($"{(gone&&back is >=0 and <600&&lit==0?"PASS":"FAIL")} caching off and on: lost {gone}, new picture after {back} ms, bar brightness {lit}");
  inp=near; Pump(300); L($"{(Strip()?"PASS":"FAIL")} the first visit after that is a partial fade"); inp=idle; Pump(400);
  Shift=90; Clock=60; q.Enqueue(()=>InvalidateRect(bar,0,true)); Pump(100); c.LookChanged(); bool always=true; long renewed=-1; lit=0; lost.Restart();
  while(lost.ElapsedMilliseconds<4000&&renewed<0){ Pump(5); always&=c.HasCachedArtwork; lit=Math.Max(lit,Bright()); if((StripPixel(sh.Art!)&255)==60)renewed=lost.ElapsedMilliseconds; }
  L($"{(always&&renewed is >=0 and <2300&&lit==0?"PASS":"FAIL")} new colors in Windows: a picture at all times {always}, the new one after {renewed} ms, bar brightness {lit}");
  c.Toggle(false); Native.TryGetWindowBounds(bar,out var e); L($"off: layered={(Native.GetWindowLong(bar,-20)&0x80000)!=0} y={e.Y} journal={File.Exists(j)}"); quit=true; t.Join(); }
 [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct WC{public uint s;public nint p;public int a,b;public nint i,ic,cu,br;public string? m;public string c;}
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern ushort RegisterClassW(in WC c); [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern nint CreateWindowExW(int ex,string c,string t,uint st,int x,int y,int w,int h,nint p,nint m,nint i,nint z);
 static void Cover(){ nint def=NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"),"DefWindowProcW"); foreach(var n in new[]{"WorkerW","Progman","Game","App","SHELLDLL_DefView","MyList"})RegisterClassW(new WC{p=def,c=n}); NativeLibrary.Load("comctl32.dll"); Application.EnableVisualStyles();
  var sc=new Rectangle(0,0,800,600); nint M(string n,int x,int y,int w,int h)=>CreateWindowExW(0,n,n,0x90000000,x,y,w,h,0,0,0,0); using var lv=new ListView(); lv.CreateControl();
  nint work=M("WorkerW",0,0,800,600); nint view=CreateWindowExW(0,"SHELLDLL_DefView","",0x50000000,0,0,800,600,work,0,0,0); nint list=CreateWindowExW(0,"SysListView32","",0x50000000,0,0,800,600,view,0,0,0); nint game=M("Game",0,0,800,600), app=M("App",100,100,300,300), app2=M("App",1000,100,300,300);
  void Top(nint h)=>Native.SetWindowPos(h,0,0,0,0,0,NA|NM|NS); Pump(30); var st=WindowStack.Snapshot(); L($"desktop found {DesktopCoverage.FindDesktop(st)==work} list={list!=0}");
  bool C(nint fg)=>new DesktopCoverage(false).IsCovered(sc,fg,1);
  void E(string n,bool want,bool got)=>L($"{(want==got?"PASS":"FAIL")} {n}: covered={got}");
  Top(app);Top(game); E("game in front",true,C(game)); E("game visible, desktop on display 2 clicked",true,C(work)); E("game visible, foreground 0",true,C(0)); E("game visible, app on display 2 active",true,C(app2)); Top(app); E("app active in front of game (same pid in this fixture => stays covered)",true,C(app)); Top(work); E("Win+D: desktop raised over game",false,C(work)); }
 // As on the real bar: at opacity 0 Windows finds the window below it instead, here an app.
 static void Flick(){ var dock=new Rectangle(0,2120,3840,40);
  foreach(int from in new[]{2000,2085}) foreach(bool refuse in new[]{false,true}){ var m=new Mem(Snap(1000,dock)); string j=Path.Combine(Dir,"f.json"); File.Delete(j); Point? at=null;
   using var c=new TaskbarFadeController(m,j,"--taskbar-sim-guard",_=>new TaskbarInput(at,false,false,OverApp:at is {} p&&dock.Contains(p)&&m.A==0)); c.Configure(new(1,CacheIconArtwork:true,LocalTaskbarFade:true,IdleFadeMilliseconds:0)); c.Toggle(true); Pump(500);
   at=new Point(300,from); Pump(500); bool lit=m.Art!.Shown; if(refuse){ m.StripOk=false; Pump(30); } at=new Point(300,2140); var w=Stopwatch.StartNew(); long ok=-1; while(w.ElapsedMilliseconds<600){ Pump(2); if(ok<0&&m.A!=0)ok=w.ElapsedMilliseconds; }
   bool stays=refuse?m.A==255:m.A==1&&m.Art!.Shown; L($"{(lit&&stays&&ok is >=0 and <60?"PASS":"FAIL")} a flick onto the bar from y={from}{(refuse?" while the strip is refused":"")}: clickable after {ok} ms, stays {stays}"); c.Toggle(false); } }
 internal static void Run(StringBuilder report,string path,Action what){ Dir=Path.GetFullPath(path)+$".{Environment.ProcessId}"; Directory.CreateDirectory(Dir); R.Clear(); try{ what(); } finally { report.Append(R); Directory.Delete(Dir,true); } if(R.ToString().Contains("FAIL")) throw new InvalidOperationException("A taskbar scenario failed."); }
 internal static void States(){ Ctl(); Flick(); FocusAndHandover(); } internal static void Windows()=>Real(); internal static void Coverage()=>Cover();
 internal static int Guard(string token){ string b=$"Local\\DesktopIconHider.NativeTaskbar.{token}."; try{ using var r=EventWaitHandle.OpenExisting(b+"ready"); using var d=EventWaitHandle.OpenExisting(b+"done"); using var y=EventWaitHandle.OpenExisting(b+"retry"); r.Set(); return WaitHandle.WaitAny([d,y],180000)==0?0:1; }catch{return 1;} }
}
}
#endif
