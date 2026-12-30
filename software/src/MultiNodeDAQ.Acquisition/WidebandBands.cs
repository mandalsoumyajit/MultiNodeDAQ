using System.Security.Cryptography;
using System.Text;
namespace MultiNodeDAQ.Acquisition;

public static class WidebandBands
{
    /// <summary>The stream has no board number, so the identity follows from the name that the user gave.</summary>
    public static string UnitOf(string name)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("wideband:"+name)).AsSpan(0,16));
}
