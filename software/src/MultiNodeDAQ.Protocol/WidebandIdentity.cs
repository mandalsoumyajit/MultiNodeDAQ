using System.Buffers.Binary;
using System.Security.Cryptography;
namespace MultiNodeDAQ.Protocol;

/// <summary>What a wideband node says about itself when a PC asks the network. Anyone can ask, and nothing in the answer is
/// secret. It is signed with the access token, so that only a PC that knows the token can tell a real answer from a forged one.</summary>
/// <param name="Id">MAC address of the radio, which stays the same for the life of the node.</param>
/// <param name="Port">TCP port for the connection.</param>
public sealed record WidebandIdentity(string Id,int Port,int Board,bool HasClient,bool FpgaRuns,bool Detector,int Axes,uint Rate,uint UptimeMs,string Version,byte[] Raw)
{
    /// <summary>UDP port of the question, the same number as that of the stream.</summary>
    public const int AskedPort=WidebandWire.Port;
    public const int QuestionSize=24,AnswerSize=80,NonceSize=16;
    private const int SignedSize=48;
    /// <summary>In deep sleep except for this moment. It sleeps again if nobody connects.</summary>
    public bool WillSleep=>(Raw[5]&8)!=0;
    public string BoardName=>Board switch{0=>"simulated",4=>"W0.4-R4",5=>"W0.4-R5",_=>"board "+Board};
    /// <param name="direct">For one address only. Otherwise each node waits up to 0.2 s, or all would answer at once.</param>
    public static byte[] Question(ReadOnlySpan<byte> nonce,bool direct)
    {
        Wire.Check(nonce.Length==NonceSize,"nonce of 16 bytes");byte[] b=new byte[QuestionSize];"AXQ1"u8.CopyTo(b);b[4]=(byte)(direct?1:0);nonce.CopyTo(b.AsSpan(8));return b;
    }
    /// <summary>The random number of a question, or null if this is none.</summary>
    public static byte[]? Nonce(ReadOnlySpan<byte> question)=>question.Length==QuestionSize && question[..4].SequenceEqual("AXQ1"u8)?question[8..].ToArray():null;
    /// <summary>Returns null for anything that is no answer to the question with this random number.</summary>
    public static WidebandIdentity? Parse(ReadOnlySpan<byte> b,ReadOnlySpan<byte> nonce)
    {
        if(b.Length!=AnswerSize || !b[..4].SequenceEqual("AXI1"u8) || !b[32..48].SequenceEqual(nonce))return null;
        int port=BinaryPrimitives.ReadUInt16BigEndian(b[14..]);if(port==0 || b[8..14].IndexOfAnyExcept((byte)0)<0)return null;
        return new(string.Join(':',b[8..14].ToArray().Select(x=>x.ToString("X2"))),port,b[4],(b[5]&1)!=0,(b[5]&2)!=0,(b[5]&4)!=0,b[6],BinaryPrimitives.ReadUInt32BigEndian(b[16..]),BinaryPrimitives.ReadUInt32BigEndian(b[20..]),Convert.ToHexStringLower(b[24..32]),b.ToArray());
    }
    public bool SignedWith(ReadOnlySpan<byte> token)=>CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(token,Raw.AsSpan(0,SignedSize)),Raw.AsSpan(SignedSize));
    /// <summary>For the simulated node.</summary>
    public static byte[] Answer(string id,int port,byte state,int axes,uint rate,uint uptime,ReadOnlySpan<byte> nonce,ReadOnlySpan<byte> token)
    {
        byte[] b=new byte[AnswerSize];"AXI1"u8.CopyTo(b);b[5]=state;b[6]=(byte)axes;Convert.FromHexString(Check(id).Replace(":","")).CopyTo(b,8);BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14),(ushort)port);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16),rate);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20),uptime);nonce.CopyTo(b.AsSpan(32));HMACSHA256.HashData(token,b.AsSpan(0,SignedSize)).CopyTo(b,SignedSize);return b;
    }
    public static string Check(string id)
    {
        Wire.Check(id.Length==17 && id.Where((_,i)=>i%3==2).All(c=>c==':') && id.Where((_,i)=>i%3!=2).All(char.IsAsciiHexDigit),"identity of a node: a MAC address such as 02:00:00:00:00:01");return id.ToUpperInvariant();
    }
}
