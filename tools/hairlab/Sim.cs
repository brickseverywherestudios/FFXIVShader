using System;using System.Collections.Generic;using System.Linq;using System.Numerics;using System.Threading.Tasks;using FFXIVShader.Render;
/// <summary>
/// The hair's movement in C#, to try it outside the game (StrandSim.hlsl and StrandPose.hlsl, same steps and numbers).
/// </summary>
public sealed class Sim
{
    const int L=StrandGrowth.Segments,P=L+1;
    readonly Vector3[] rest;readonly bool[] fuzz;readonly uint[] guides;readonly StrandGrowth.Link[] links;
    readonly Vector3[] x,v,disp;readonly float[] glen;readonly int n;
    Matrix4x4 last=Matrix4x4.Identity;bool started;
    public static readonly Vector3 Head=new(0,1.485f,0.012f);
    /// <summary>Old way, for comparison: every strand for itself.</summary>
    public bool Alone;
    public Sim(Vector3[] rest,bool[] fuzz,uint[] guides,StrandGrowth.Link[] links){this.rest=rest;this.fuzz=fuzz;this.guides=guides;this.links=links;n=guides.Length;x=new Vector3[n*P];v=new Vector3[n*P];disp=new Vector3[n*P];glen=new float[n];}
    static Vector3 N(Vector3 a)=>Vector3.Normalize(a+new Vector3(1e-9f));
    static Vector3 Turn(Vector3 v,Vector3 a,Vector3 b){var ax=Vector3.Cross(a,b);var c=Vector3.Dot(a,b);return c<-0.9f?v:v*c+Vector3.Cross(ax,v)+ax*(Vector3.Dot(ax,v)/(1+c));}
    static float Rate(float r,float h)=>1-MathF.Exp(-r*h);
    static float Smooth(float a,float b,float t){t=Math.Clamp((t-a)/(b-a),0,1);return t*t*(3-2*t);}
    // capsules: head, neck (with the head), chest, shoulders (with the body)
    static readonly (Vector3 A,Vector3 B,float R,bool Head)[] Body={(new(0,1.505f,.012f),new(0,1.47f,.005f),.088f,true),(new(0,1.36f,0),new(0,1.42f,0),.045f,true),(new(0,1.30f,-.01f),new(0,1.15f,0),.095f,false),(new(-.13f,1.30f,-.01f),new(.13f,1.30f,-.01f),.055f,false)};
    static Vector3 Away(Vector3 p,Vector3 a,Vector3 b,out float l){var ab=b-a;var d=p-(a+ab*Math.Clamp(Vector3.Dot(p-a,ab)/Math.Max(ab.LengthSquared(),1e-8f),0,1));l=d.Length();return l>1e-5f?d/l:Vector3.UnitY;}
    static Vector3 Out(Vector3 p,Vector3 style,Matrix4x4 head,Matrix4x4 body){foreach(var c in Body){var m=c.Head?head:body;Vector3 a=Vector3.Transform(c.A,m),b=Vector3.Transform(c.B,m);Away(style,a,b,out var sl);var w=Away(p,a,b,out var l);var keep=Math.Min(c.R,sl);if(l<keep)p+=w*(keep-l);}return p;}

    /// <param name="style">every strand point of the posed hairstyle</param>
    public Vector3[] Frame(Vector3[] style,Matrix4x4 head,Matrix4x4 body,float dt,float time)
    {
        var centre=Vector3.Transform(Head,head);
        if(!started){for(int g=0;g<n;g++)for(int k=0;k<P;k++)x[g*P+k]=style[guides[g]*P+k];started=true;last=head;}
        // The hair's world mostly moves with the head; only this much of a movement is felt as a pull.
        const float FeltMove=.6f,FeltTurn=.55f;
        Vector3 before=Vector3.Transform(Head,last);
        var turn=Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(head)*Quaternion.Inverse(Quaternion.CreateFromRotationMatrix(last)));
        var part=Quaternion.Slerp(Quaternion.Identity,turn.W<0?-turn:turn,1-FeltTurn);var shift=(centre-before)*(1-FeltMove);last=head;
        int steps=dt<=0?0:Math.Clamp((int)MathF.Round(dt*120),1,6);float h=steps==0?0:dt/steps;
        Parallel.For(0,n,g=>
        {
            var s0=(int)guides[g]*P;var fz=fuzz[guides[g]];var size=new float[P];float len=0;
            for(int k=1;k<P;k++){size[k]=(style[s0+k]-style[s0+k-1]).Length();len+=size[k];}
            glen[g]=len;var X=new Vector3[P];var V=new Vector3[P];
            for(int k=0;k<P;k++){X[k]=Vector3.Transform(x[g*P+k]-before,part)+before+shift;V[k]=Vector3.Transform(v[g*P+k],part);}
            var jump=style[s0]-X[0];var was=new Vector3[P];var pulled=new Vector3[P+1];
            for(int s=1;s<=steps;s++)
            {
                var behind=-jump*(1-s/(float)steps);was[0]=X[0];X[0]=style[s0]+behind;
                var air=new Vector3(.5f,0,.2f)*(.6f+.4f*MathF.Sin(time*1.1f+Vector3.Dot(style[s0+L],new(2,1,2))));
                for(int k=1;k<P;k++){was[k]=X[k];V[k]+=(new Vector3(0,fz?0:-1.5f,0)+(air-V[k])*(fz?8:3f))*h;X[k]+=V[k]*h;}
                float along=0;
                for(int k=1;k<P;k++)
                {
                    along+=size[k];float t=k/(float)L;
                    // On the skull hair lies still; the further it hangs off, the freer.
                    float off=(style[s0+k]-centre).Length();float free=Smooth(.10f,.17f,off)*Smooth(0,.12f,along);
                    float home=fz?60:60+(1.5f-60)*free;
                    X[k]=Vector3.Lerp(X[k],style[s0+k]+behind,k==1?1:Rate(home,h));var p0=X[k];
                    if(k>1){var was0=N(style[s0+k-1]-style[s0+k-2]);var now=N(X[k-1]-X[k-2]);X[k]=Vector3.Lerp(X[k],X[k-1]+Turn(style[s0+k]-style[s0+k-1],was0,now),Rate(fz?60:20,h));}
                    pulled[k]=X[k]-p0;
                    if(!fz)X[k]=Out(X[k]-behind,style[s0+k],head,body)+behind;
                    var put=X[k-1]+N(X[k]-X[k-1])*size[k];pulled[k]+=put-X[k];X[k]=put;
                    // Never further from its place than 60% of the hair up to here.
                    var d=X[k]-style[s0+k]-behind;var dl=d.Length();var most=along*.6f;if(dl>most)X[k]-=d*(1-most/dl);
                }
                pulled[P]=default;for(int k=1;k<P;k++)V[k]=(X[k]-was[k]-pulled[k+1]*.9f)/h;
            }
            for(int k=0;k<P;k++){x[g*P+k]=X[k];v[g*P+k]=V[k];disp[g*P+k]=X[k]-style[s0+k];}
        });
        // Everyone else.
        var r=new Vector3[style.Length];
        Vector3 At(uint g,float s){float f=Math.Clamp(s/Math.Max(glen[g],1e-5f),0,1)*L;int i=Math.Min((int)f,L-1);return Vector3.Lerp(disp[g*P+i],disp[g*P+i+1],f-i);}
        Parallel.For(0,style.Length/P,i=>
        {
            var l=links[i];int o=i*P;float along=0;r[o]=style[o];
            for(int k=1;k<P;k++)
            {
                var size=(style[o+k]-style[o+k-1]).Length();along+=size;
                var p=style[o+k]+At(l.A,along)*l.Wa+At(l.B,along)*l.Wb+At(l.C,along)*l.Wc;
                if(!fuzz[i])p=Out(p,style[o+k],head,body);
                r[o+k]=r[o+k-1]+N(p-r[o+k-1])*size;
            }
        });
        return r;
    }
}
