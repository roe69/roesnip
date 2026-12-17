using System.Globalization;
using RoeSnip.Core.Color;

namespace RoeSnip.Platform.Linux;

/// <summary>GLSL ES 3.00 sources of the recording tone-map passes on the RGBA16F PQ BT.2020 target:
/// a max reduction (the frame max M that decides ToneMapper's whole-frame pass-through) and the
/// tone map itself. The math is <see cref="PqSdrMath"/> line for line, built from the same
/// <see cref="PqBt2020"/> constants; change one and the other, and the test, together.</summary>
internal static class RecordingToneShader
{
    /// <summary>Edge of the block one reduction fragment scans.</summary>
    public const int ReduceBlock = 16;

    public const string Vertex = "#version 300 es\nvoid main(){vec2 p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));" +
        "gl_Position=vec4(p*2.0-1.0,0.0,1.0);}";

    private static string F(double v) => Lit(v.ToString("R", CultureInfo.InvariantCulture));

    private static string F(float v) => Lit(v.ToString("R", CultureInfo.InvariantCulture));

    private static string Lit(string s)
    {
        if (!s.Contains('.') && !s.Contains('E')) s += ".0";
        return "(" + s + ")";
    }

    private static string Common() =>
        "#version 300 es\nprecision highp float;precision highp int;\n" +
        "uniform highp sampler2D src;uniform ivec2 origin;\n" +
        "float pq(float e){if(!(e>0.0))return 0.0;e=min(e,1.0);float p=pow(e," + F(1.0 / PqBt2020.M2) + ");" +
        "float num=max(p-" + F(PqBt2020.C1) + ",0.0);float den=" + F(PqBt2020.C2) + "-" + F(PqBt2020.C3) + "*p;" +
        "return 10000.0*pow(num/den," + F(1.0 / PqBt2020.M1) + ")/" + F(PqBt2020.ReferenceWhiteNits) + ";}\n" +
        "vec3 lin(ivec2 q){vec3 e=texelFetch(src,q,0).rgb;float r=pq(e.r),g=pq(e.g),b=pq(e.b);return max(vec3(" +
        F(PqBt2020.M00) + "*r+" + F(PqBt2020.M01) + "*g+" + F(PqBt2020.M02) + "*b," +
        F(PqBt2020.M10) + "*r+" + F(PqBt2020.M11) + "*g+" + F(PqBt2020.M12) + "*b," +
        F(PqBt2020.M20) + "*r+" + F(PqBt2020.M21) + "*g+" + F(PqBt2020.M22) + "*b),0.0);}\n";

    /// <summary>Per output texel: the largest linear channel of its block of the region.</summary>
    public static string ReduceFragment() => Common() +
        "uniform ivec2 size;out vec4 o;\n" +
        "void main(){ivec2 b=ivec2(gl_FragCoord.xy)*" + ReduceBlock + ";float m=0.0;" +
        "for(int y=0;y<" + ReduceBlock + ";y++){for(int x=0;x<" + ReduceBlock + ";x++){ivec2 p=b+ivec2(x,y);" +
        "if(p.x<size.x&&p.y<size.y){vec3 c=lin(origin+p);m=max(m,max(c.r,max(c.g,c.b)));}}}" +
        "o=vec4(m,0.0,0.0,1.0);}\n";

    /// <summary>Region pixel to BGRA bytes (written as R,G,B,A so a RGBA readback is B,G,R,A).</summary>
    public static string ToneFragment() => Common() +
        "uniform float knee;uniform float peak;uniform int passThrough;out vec4 o;\n" +
        "const float bayer[16]=float[16](0.,8.,2.,10.,12.,4.,14.,6.,3.,11.,1.,9.,15.,7.,13.,5.);\n" +
        "float enc(float l){return l<=0.0031308?l*12.92:1.055*pow(l,1.0/2.4)-0.055;}\n" +
        "float qz(float v){return floor(clamp(v,0.0,1.0)*255.0+0.5)/255.0;}\n" +
        "void main(){ivec2 ip=ivec2(gl_FragCoord.xy);vec3 c=lin(origin+ip);float pm=max(c.r,max(c.g,c.b));float d=0.0;\n" +
        "if(passThrough==0&&pm>knee){float t=(min(pm,peak)-knee)/(peak-knee);float t2=t*t;float t3=t2*t;" +
        "float f=(2.0*t3-3.0*t2+1.0)*knee+(t3-2.0*t2+t)*(peak-knee)+(-2.0*t3+3.0*t2);c*=f/pm;" +
        "d=((bayer[(ip.y&3)*4+(ip.x&3)]+0.5)/16.0-0.5)/255.0;}\n" +
        "c=clamp(c,0.0,1.0);vec3 e=vec3(enc(c.r),enc(c.g),enc(c.b))+d;o=vec4(qz(e.b),qz(e.g),qz(e.r),1.0);}\n";
}
