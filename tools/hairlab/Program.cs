// Draws the ribbons and strands of one hair model outside the game: dotnet run, pictures (PPM) land in out/.
// Model.cs is a copy of Render/Scene/CharacterModel.cs that also keeps the second uv set.
using System;using System.IO;using System.Linq;using System.Numerics;using System.Collections.Generic;using FFXIVShader.Render;using Lumina.Data.Files;
Directory.CreateDirectory("out");
var data=new Lumina.GameData(@"C:\Program Files (x86)\SquareEnix\FINAL FANTASY XIV - A Realm Reborn\game\sqpack",new Lumina.LuminaOptions{PanicOnSheetChecksumMismatch=false});
(int W,int H,byte[] D) Tex(string p){var b=data.GetFile<TexFile>(p)!.TextureBuffer.Filter(0,0,TexFile.TextureFormat.B8G8R8A8);return(b.Width,b.Height,b.RawData);}
byte[] Ch(byte[] d,int c)=>Enumerable.Range(0,d.Length/4).Select(i=>d[i*4+c]).ToArray();
void Ppm(string f,int w,int h,byte[] rgb){using var o=File.Create(f);o.Write(System.Text.Encoding.ASCII.GetBytes($"P6 {w} {h} 255\n"));o.Write(rgb);}
var m=CharacterModel.Parse(data.GetFile("chara/human/c0801/obj/hair/h0118/model/c0801h0118_hir.mdl")!.Data);
var n=Tex("chara/human/c0201/obj/hair/h0118/texture/c0201h0118_hir_norm.tex");var k=Tex("chara/human/c0201/obj/hair/h0118/texture/c0201h0118_hir_mask.tex");
var clock=System.Diagnostics.Stopwatch.StartNew();
var pic=HairPicture.From(n.W,n.H,Ch(n.D,3),Ch(k.D,3));Console.WriteLine($"flow {clock.ElapsedMilliseconds} ms");
var mesh=m.Meshes[0];var src=new StrandGrowth.Source{Positions=mesh.Positions,Uvs=mesh.Uvs,Indices=mesh.Indices,Picture=pic,Fuzz=StrandGrowth.FuzzVertices(m,mesh)};
Console.WriteLine($"fuzz vertices {src.Fuzz.Count(x=>x)} of {src.Fuzz.Length}");
// which way do triangles face? compare with "away from the head's middle"
var mid=new Vector3(0,1.46f,0);double plus=0,minus=0;for(int t=0;t+2<mesh.Indices.Length;t+=3){var a=mesh.Positions[mesh.Indices[t]];var c=Vector3.Cross(mesh.Positions[mesh.Indices[t+1]]-a,mesh.Positions[mesh.Indices[t+2]]-a);if(a.Y<1.45f||src.Fuzz[mesh.Indices[t]])continue;if(Vector3.Dot(c,a-mid)>0)plus+=c.Length();else minus+=c.Length();}
Console.WriteLine($"facing out {plus:0.0000} in {minus:0.0000}");
clock.Restart();var (pts,segs,sum)=StrandGrowth.Grow(new(){src});Console.WriteLine($"{sum} in {clock.ElapsedMilliseconds} ms");
Vector3 P(StrandGrowth.Point p,out Vector3 nn){var a=mesh.Positions[mesh.Indices[p.FirstIndex]];var b=mesh.Positions[mesh.Indices[p.FirstIndex+1]];var c=mesh.Positions[mesh.Indices[p.FirstIndex+2]];nn=Vector3.Normalize(Vector3.Cross(b-a,c-a));return a*(1-p.B1-p.B2)+b*p.B1+c*p.B2;}
if(args.Contains("sim")){
 // a rough minute in short: stand, run (with the bob of every step), turn round, stop, jump; uneven frames. Pictures of moments.
 const int PP=StrandGrowth.Segments+1;var st0=StrandGrowth.RestPoints(new(){src},pts);
 var clk=System.Diagnostics.Stopwatch.StartNew();var (guides,links)=StrandGrowth.Group(pts,st0);Console.WriteLine($"{guides.Length} guides, grouped in {clk.ElapsedMilliseconds} ms");
 var style0=new Vector3[pts.Length];for(int a=0;a<pts.Length/PP;a++)for(int q=0;q<PP;q++){int o=a*PP;Vector3 c=(st0[o+Math.Max(q-1,0)]+6*st0[o+q]+st0[o+Math.Min(q+1,PP-1)])/8;P(pts[o+q],out var nn);var tt=st0[o+Math.Min(q+1,PP-1)]-st0[o+Math.Max(q-1,0)];var side=Vector3.Cross(tt.LengthSquared()>1e-14f?Vector3.Normalize(tt):-Vector3.UnitY,nn);style0[o+q]=c+nn*pts[o+q].OffN+(side.LengthSquared()>1e-12f?Vector3.Normalize(side):default)*pts[o+q].OffB;}
 var fuzzy=Enumerable.Range(0,pts.Length/PP).Select(a=>pts[a*PP].Fuzz>.5f).ToArray();
 var sim=new Sim(style0,fuzzy,guides,links);var jitter=new Random(5);
 float pos=0,yaw=0,time=0;var shots=new List<(string Name,float T)>{("stand",1.9f),("run .2s",2.2f),("run 1s",3f),("run 2s",4f),("turn",4.15f),("turned",4.6f),("stop .1s",5.1f),("stop .4s",5.4f),("stop 1s",6f),("stop 2s",7f),("jump up",7.25f),("jump down",7.6f),("landed",7.8f),("calm",9.5f)};
 const int W=420;var sheet=new byte[W*7*W*4*3];int shot=0;double sumShake=0;int frames=0;Vector3[]? before=null;Matrix4x4 bodyWas=Matrix4x4.Identity;
 Parallel_();void Parallel_(){while(time<9.6f){float dt=1/45f*(.6f+.8f*(float)jitter.NextDouble());time+=dt;
  float speed=time<2?0:time<5?Math.Min(1,(time-2)/.15f)*6:Math.Max(0,1-(time-5)/.12f)*6;pos+=speed*dt*MathF.Cos(yaw);
  yaw=time<4.05f?0:Math.Min(1,(time-4.05f)/.22f)*MathF.PI;float run=speed/6;
  float bob=run*(.045f*MathF.Sin(time*17)),jy=time>7.1f&&time<7.75f?4.2f*(time-7.1f)-6.46f*(time-7.1f)*(time-7.1f):0;
  var body=Matrix4x4.CreateRotationX(run*.12f)*Matrix4x4.CreateRotationY(yaw)*Matrix4x4.CreateTranslation(0,bob+jy,pos);
  var nod=Matrix4x4.CreateTranslation(0,-1.4f,0)*Matrix4x4.CreateFromYawPitchRoll(run*.10f*MathF.Sin(time*8.5f),run*.07f*MathF.Sin(time*17+1),0)*Matrix4x4.CreateTranslation(0,1.4f,0);var head=nod*body;
  var style=new Vector3[pts.Length];for(int a=0;a<style.Length;a++)style[a]=Vector3.Transform(style0[a],head);
  var now=sim.Frame(style,head,body,dt,time);
  Matrix4x4.Invert(head,out var inv);var local=now.Select(p=>Vector3.Transform(p,inv)).ToArray();
  if(before!=null&&(time<2||time>9)){double d=0;for(int a=PP-1;a<local.Length;a+=PP)d+=(local[a]-before[a]).Length();sumShake+=d/(local.Length/PP)/dt;frames++;}before=local;
  if(shot<shots.Count&&time>=shots[shot].T){Matrix4x4.Invert(Matrix4x4.CreateTranslation(0,0,pos),out var cam);var offs=Enumerable.Range(0,local.Length/PP).Select(a=>a*PP+PP-1).Where(a=>!fuzzy[a/PP]&&style0[a].Y<1.36f).Select(a=>(double)(local[a]-style0[a]).Length()).OrderBy(x=>x).ToArray();Console.WriteLine($"{shots[shot].Name}: free ends {offs.Average()*100:0.0} cm from their place, nine in ten under {offs[offs.Length*9/10]*100:0.0}, most {offs[^1]*100:0.0}");
   for(int view=0;view<2;view++)Draw(now,Matrix4x4.CreateTranslation(0,-1.40f-(jy+bob),-pos)*Matrix4x4.CreateRotationY(view==0?MathF.PI/2:.35f),shot%7*W,(shot/7*2+view)*W);shot++;}
 }}
 void Draw(Vector3[] q,Matrix4x4 m,int ox,int oy){var z=new float[W*W];Array.Fill(z,-99f);var sun=Vector3.Normalize(new(.4f,.8f,.6f));
  for(int a=0;a<q.Length/PP;a++)for(int k2=0;k2<PP-1;k2++){Vector3 A=q[a*PP+k2],B=q[a*PP+k2+1];var T=Vector3.Normalize(B-A+new Vector3(1e-9f));var hh=Vector3.Normalize(sun+Vector3.Transform(Vector3.UnitZ,Matrix4x4.Transpose(m)));float th=Vector3.Dot(T,hh),sl=Vector3.Dot(T,sun);float c=.12f*segs[a*(PP-1)+k2].Tone*(.3f+.7f*MathF.Sqrt(Math.Max(0,1-sl*sl)))+.3f*MathF.Pow(MathF.Sqrt(Math.Max(0,1-th*th)),60);
   Vector3 a2=Vector3.Transform(A,m),b2=Vector3.Transform(B,m);a2=new(W/2+a2.X/.62f*W,W/2-a2.Y/.62f*W,a2.Z);b2=new(W/2+b2.X/.62f*W,W/2-b2.Y/.62f*W,b2.Z);int n2=Math.Max(1,(int)((a2-b2).Length()*1.3f));n2=Math.Min(n2,400);
   for(int e=0;e<=n2;e++){var p=Vector3.Lerp(a2,b2,e/(float)n2);int i=(int)p.X,j2=(int)p.Y;if(i<0||j2<0||i>=W||j2>=W||p.Z<z[j2*W+i])continue;z[j2*W+i]=p.Z;int o=((oy+j2)*W*7+ox+i)*3;var g=MathF.Sqrt(c)*255;sheet[o]=(byte)Math.Min(255,g);sheet[o+1]=(byte)Math.Min(255,g*.85f);sheet[o+2]=(byte)Math.Min(255,g*.75f);}}}
 Console.WriteLine($"shake while still: {sumShake/frames:0.000} m/s");Ppm("out/moves.ppm",W*7,W*4,sheet);return;}
// 1: the painting with strands drawn over it in texture space
{int w=n.W,h=n.H;var img=new byte[w*h*3];for(int i=0;i<w*h;i++)for(int c=0;c<3;c++)img[i*3+c]=(byte)(k.D[i*4+3]*(n.D[i*4+3]/255f*.8f+.2f));
 var rnd=new Random(1);int S=StrandGrowth.Segments;for(int s=0;s<segs.Length/S;s++){if(rnd.NextDouble()>.012)continue;var col=new[]{rnd.Next(80,255),rnd.Next(80,255),rnd.Next(80,255)};
  for(int q=0;q<S-1;q++){var a=segs[s*S+q].Uv;var b=segs[s*S+q+1].Uv;for(float f=0;f<1;f+=.02f){var p=Vector2.Lerp(a,b,f);int x=(int)(p.X*w),y=(int)(p.Y*h);if(x<0||y<0||x>=w||y>=h)continue;for(int c=0;c<3;c++)img[(y*w+x)*3+c]=(byte)col[c];}}}
 Ppm("out/flow.ppm",w,h,img);}
// 2: the model from several sides: left = ribbons, right = strands
const int N=900;void View(string f,float yaw,float cy,float size){
 var R=Matrix4x4.CreateRotationY(yaw);var img=new byte[N*2*N*3];var z=new float[N*2*N];Array.Fill(z,-99f);var L=Vector3.Normalize(new(.5f,.8f,.7f));
 Vector3 S2(Vector3 p){p=Vector3.Transform(p-new Vector3(0,cy,0),R);return new(N/2+p.X/size*N,N/2-p.Y/size*N,p.Z);}
 void Put(int off,float x,float y,float d,Vector3 c){int i=(int)x,j=(int)y;if(i<0||j<0||i>=N||j>=N)return;int o=j*2*N+i+off;if(d<z[o])return;z[o]=d;for(int e=0;e<3;e++){var v=e==0?c.X:e==1?c.Y:c.Z;img[o*3+e]=(byte)(255*Math.Clamp(MathF.Sqrt(v),0,1));}}
 for(int t=0;t+2<mesh.Indices.Length;t+=3){int ia=mesh.Indices[t],ib=mesh.Indices[t+1],ic=mesh.Indices[t+2];var A=S2(mesh.Positions[ia]);var B=S2(mesh.Positions[ib]);var C=S2(mesh.Positions[ic]);
  int x0=(int)Math.Min(A.X,Math.Min(B.X,C.X)),x1=(int)Math.Max(A.X,Math.Max(B.X,C.X)),y0=(int)Math.Min(A.Y,Math.Min(B.Y,C.Y)),y1=(int)Math.Max(A.Y,Math.Max(B.Y,C.Y));float D=(B.X-A.X)*(C.Y-A.Y)-(C.X-A.X)*(B.Y-A.Y);if(Math.Abs(D)<1e-6)continue;
  for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++){float b1=((x+.5f-A.X)*(C.Y-A.Y)-(C.X-A.X)*(y+.5f-A.Y))/D,b2=((B.X-A.X)*(y+.5f-A.Y)-(x+.5f-A.X)*(B.Y-A.Y))/D;if(b1<0||b2<0||b1+b2>1)continue;
   var uv=mesh.Uvs[ia]*(1-b1-b2)+mesh.Uvs[ib]*b1+mesh.Uvs[ic]*b2;if(pic.SolidAt(uv)<.5f)continue;int px=Math.Clamp((int)(uv.X*k.W),0,k.W-1),py=Math.Clamp((int)(uv.Y*k.H),0,k.H-1);float g=k.D[(py*k.W+px)*4+3]/255f;var col=new Vector3(.30f,.20f,.15f)*g*g;if(src.Fuzz[ia])col=new Vector3(.3f,.3f,.15f)*g*g;Put(0,x,y,A.Z*(1-b1-b2)+B.Z*b1+C.Z*b2,col);}}
 int S=StrandGrowth.Segments;for(int s=0;s<segs.Length/S;s++)for(int q=0;q<S;q++){var p0=pts[s*(S+1)+q];var p1=pts[s*(S+1)+q+1];var a=P(p0,out var n0);var b=P(p1,out var n1);var T=b-a;if(T.Length()<1e-7)continue;T=Vector3.Normalize(T);var s0=Vector3.Normalize(Vector3.Cross(T,n0));var s1=Vector3.Normalize(Vector3.Cross(T,n1));a+=n0*p0.OffN+s0*p0.OffB;b+=n1*p1.OffN+s1*p1.OffB;T=Vector3.Normalize(b-a);
  var sl=Vector3.Dot(T,L);var V=Vector3.Transform(Vector3.UnitZ,Matrix4x4.Transpose(R));var H=Vector3.Normalize(L+V);var th=Vector3.Dot(T,H);var col=new Vector3(.30f,.20f,.15f)*segs[s*S+q].Tone*(.25f+.75f*MathF.Sqrt(Math.Max(0,1-sl*sl)))*.8f+new Vector3(.25f)*MathF.Pow(MathF.Sqrt(Math.Max(0,1-th*th)),60);
  var A=S2(a);var B=S2(b);int st=Math.Max(1,(int)(new Vector2(A.X-B.X,A.Y-B.Y).Length()*1.5f));for(int e=0;e<=st;e++){var c=Vector3.Lerp(A,B,e/(float)st);Put(N,c.X,c.Y,c.Z,col);}}
 Ppm(f,N*2,N,img);}
View("out/front.ppm",0,1.42f,.42f);View("out/side.ppm",MathF.PI/2,1.42f,.42f);View("out/back.ppm",MathF.PI,1.42f,.42f);View("out/ear.ppm",MathF.PI,1.46f,.2f);
