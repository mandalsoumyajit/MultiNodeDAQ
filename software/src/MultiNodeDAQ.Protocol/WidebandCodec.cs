using System.Buffers.Binary;
using System.Numerics;
namespace MultiNodeDAQ.Protocol;

/// <summary>CRC-32 as in Wire.Crc, eight bytes at a time.</summary>
public static class Crc32
{
    private static readonly uint[] table=Build();
    private static uint[] Build()
    {
        var t=new uint[2048];
        for(uint i=0;i<256;i++){uint c=i;for(int j=0;j<8;j++)c=(c>>1)^((c&1)!=0?0xedb88320u:0);t[i]=c;}
        for(int i=256;i<2048;i++)t[i]=(t[i-256]>>8)^t[t[i-256]&255];
        return t;
    }
    public static uint Compute(ReadOnlySpan<byte> d)
    {
        uint c=~0u;var t=table;
        while(d.Length>=8)
        {
            uint a=BinaryPrimitives.ReadUInt32LittleEndian(d)^c,b=BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
            c=t[1792+(a&255)]^t[1536+(a>>8&255)]^t[1280+(a>>16&255)]^t[1024+(a>>24)]^t[768+(b&255)]^t[512+(b>>8&255)]^t[256+(b>>16&255)]^t[b>>24];
            d=d[8..];
        }
        foreach(byte x in d)c=(c>>8)^t[(c^x)&255];
        return ~c;
    }
}

/// <summary>Lossless packing of one block. Reference: live_codec.py of the node.</summary>
public static class WidebandCodec
{
    private const int Parts=8,Warm=3,Widest=24;
    private static int S24(ReadOnlySpan<byte> b,int p)=>(b[p]<<24|b[p+1]<<16|b[p+2]<<8)>>8;
    public static int[] Samples(WidebandBlock b){var x=new int[b.Samples];Decode(b.Payload,b.Coding,x);return x;}
    public static void Decode(ReadOnlySpan<byte> data,int coding,Span<int> x)
    {
        int n=x.Length;Wire.Check(n>=16 && n%Parts==0,"sample count");
        if(coding==0)
        {
            Wire.Check(data.Length==3*n,"plain block size");
            for(int i=0;i<n;i++)x[i]=S24(data,3*i);
            return;
        }
        Wire.Check(coding==1 && data.Length>=15,"packed block");
        for(int i=0;i<Warm;i++)x[i]=S24(data,3*i);
        int a=data[9]<<16|data[10]<<8|data[11],b=data[12]<<16|data[13]<<8|data[14],order=a>>20;
        Span<int> width=stackalloc int[Parts];
        for(int i=0;i<4;i++){width[i]=a>>(15-5*i)&31;width[4+i]=b>>(15-5*i)&31;}
        Wire.Check(order<=3 && b>>20==0,"packing order");foreach(int w in width)Wire.Check(w<=Widest,"packing width");
        // First all upper parts: as many zeros as their value, then a one.
        int bits=data.Length*8,at=120;
        for(int i=Warm;i<n;i++)
        {
            int q=0;ulong w=Load(data,at);
            while(w==0){q+=56;at+=56;Wire.Check(at<bits,"packed block ends early");w=Load(data,at);}
            int zeros=BitOperations.LeadingZeroCount(w);x[i]=q+zeros;at+=zeros+1;
        }
        // Then the lower bits, and the running sums that undo the differences.
        long v=x[2],d1=v-x[1],d2=v-2L*x[1]+x[0];int part=n/Parts;
        for(int j=0;j<Parts;j++)
        {
            int k=width[j],to=(j+1)*part;
            for(int i=Math.Max(Warm,j*part);i<to;i++)
            {
                long u=(long)x[i]<<k;
                if(k>0){u|=(long)(Load(data,at)>>(64-k));at+=k;}
                long r=(u>>1)^-(u&1);
                switch(order)
                {
                    case 0:v=r;break;
                    case 1:v+=r;break;
                    case 2:d1+=r;v+=d1;break;
                    default:d2+=r;d1+=d2;v+=d1;break;
                }
                Wire.Check(v is >=-8388608 and <=8388607,"sample range");x[i]=(int)v;
            }
        }
        Wire.Check(at<=bits && bits-at<24,"packed block length");
    }
    /// <summary>The next 57 or more bits, zeros after the end.</summary>
    private static ulong Load(ReadOnlySpan<byte> b,int bit)
    {
        int p=bit>>3;ulong w=0;
        if(p+8<=b.Length)w=BinaryPrimitives.ReadUInt64BigEndian(b[p..]);
        else for(int i=p;i<p+8;i++)w=w<<8|(i<b.Length?b[i]:(byte)0);
        return w<<(bit&7);
    }
    /// <summary>Payload and coding of one block. Used by the simulated node.</summary>
    public static (byte[] Payload,int Coding) Encode(ReadOnlySpan<int> x)
    {
        int n=x.Length,part=n/Parts;var u=new long[4,n];var totals=new long[4,Parts];var sums=new long[4];
        for(int i=0;i<n;i++)
        {
            long r0=x[i],r1=r0-(i>0?x[i-1]:0),p1=i>0?x[i-1]-(i>1?x[i-2]:0L):0,p2=i>1?x[i-2]-(i>2?x[i-3]:0L):0;
            long r2=r1-p1,r3=r2-(p1-p2);if(i<Warm)continue;
            Set(0,r0);Set(1,r1);Set(2,r2);Set(3,r3);
            void Set(int o,long r){long z=r<0?-2*r-1:2*r;u[o,i]=z;totals[o,i/part]+=z;sums[o]+=z;}
        }
        int order=Array.IndexOf(sums,sums.Min());var width=new int[Parts];
        for(int j=0;j<Parts;j++)width[j]=Math.Min(Widest,BitOperations.Log2((ulong)(totals[order,j]*11/(16*part))<<1|1));
        long bits=120;for(int i=Warm;i<n;i++)bits+=(u[order,i]>>width[i/part])+1+width[i/part];
        int size=(int)((bits+23)/24*3);
        if(size>=3*n){var plain=new byte[3*n];for(int i=0;i<n;i++)P24(plain,3*i,x[i]);return(plain,0);}
        var data=new byte[size];for(int i=0;i<Warm;i++)P24(data,3*i,x[i]);
        P24(data,9,order<<20|width[0]<<15|width[1]<<10|width[2]<<5|width[3]);P24(data,12,width[4]<<15|width[5]<<10|width[6]<<5|width[7]);
        long at=120;
        for(int i=Warm;i<n;i++){at+=u[order,i]>>width[i/part];data[at>>3]|=(byte)(128>>(int)(at&7));at++;}
        for(int i=Warm;i<n;i++)for(int k=width[i/part]-1;k>=0;k--,at++)if((u[order,i]>>k&1)!=0)data[at>>3]|=(byte)(128>>(int)(at&7));
        return(data,1);
    }
    public static void P24(Span<byte> b,int p,int v){b[p]=(byte)(v>>16);b[p+1]=(byte)(v>>8);b[p+2]=(byte)v;}
}
