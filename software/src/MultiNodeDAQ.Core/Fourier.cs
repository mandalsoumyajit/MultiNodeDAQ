using System.Numerics;
namespace MultiNodeDAQ.Core;

/// <summary>Fast Fourier transform for lengths 2^k and 3*2^k, which cover both sample rates of the node.</summary>
public sealed class Fourier
{
    private readonly int[] order;
    private readonly Complex[] turn;
    private readonly int half;          // power-of-two part
    public int Size {get;}
    public Fourier(int size)
    {
        half=size%3==0?size/3:size;
        if(size<2 || half<2 || !BitOperations.IsPow2(half))throw new ArgumentException("Size must be 2^k or 3*2^k");
        Size=size;turn=Enumerable.Range(0,size).Select(i=>Complex.FromPolarCoordinates(1,-2*Math.PI*i/size)).ToArray();
        int bits=BitOperations.Log2((uint)half);order=new int[half];
        for(int i=0;i<half;i++){int r=0;for(int b=0;b<bits;b++)r|=(i>>b&1)<<(bits-1-b);order[i]=r;}
    }
    public void Forward(Complex[] x)
    {
        if(x.Length!=Size)throw new ArgumentException("Wrong length");
        if(Size==half){Power2(x,x.ToArray(),0,1);return;}
        var part=new Complex[3][];
        for(int k=0;k<3;k++)Power2(part[k]=new Complex[half],x,k,3);
        for(int i=0;i<Size;i++)x[i]=part[0][i%half]+turn[i]*part[1][i%half]+turn[2L*i%Size]*part[2][i%half];
    }
    private void Power2(Complex[] y,Complex[] x,int from,int stride)
    {
        for(int i=0;i<half;i++)y[i]=x[from+stride*order[i]];
        for(int len=2;len<=half;len*=2)
        {
            int step=Size/len,h=len/2;
            for(int i=0;i<half;i+=len)for(int k=0;k<h;k++){var a=y[i+k];var b=y[i+k+h]*turn[k*step];y[i+k]=a+b;y[i+k+h]=a-b;}
        }
    }
}
