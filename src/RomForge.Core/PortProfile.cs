using System.Text.Json;
namespace RomForge.Core;
public sealed record PortProfile(string Codename,string Soc,string Abi,int BaseAndroid,int DonorAndroid,int StockMajor,bool StockRequired,int? StockAndroid=null,string? StockIncremental=null)
{
    public static PortProfile Read(Stream source)
    {
        // Profile is data, not a script. Flash enablement is never accepted.
        using var copy=new MemoryStream();
        byte[] buffer=new byte[8192];int n;
        while((n=source.Read(buffer,0,buffer.Length))!=0)
        {if(copy.Length+n>1024*1024)throw new InvalidDataException("Profile too large.");copy.Write(buffer,0,n);}
        copy.Position=0;
        using var doc=JsonDocument.Parse(copy,new JsonDocumentOptions{MaxDepth=16});
        var root=doc.RootElement;
        if(root.GetProperty("schemaVersion").GetInt32()!=1||root.GetProperty("flashEnabled").GetBoolean()||
            !root.GetProperty("reviewRequired").GetBoolean())throw new InvalidDataException("Unsupported or unsafe profile.");
        var b=root.GetProperty("base");var d=root.GetProperty("donor");var s=root.GetProperty("stock");
        string Required(string key)
        {
            string v=root.GetProperty(key).GetString()??"";
            if(v.Length==0||v.Length>128||!v.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))
                throw new InvalidDataException("Invalid profile field: "+key);
            return v;
        }
        int ba=b.GetProperty("android").GetInt32(),da=d.GetProperty("android").GetInt32(),major=s.GetProperty("major").GetInt32();
        if(ba<=0||da<=0||major<=0||!s.GetProperty("required").GetBoolean())
            throw new InvalidDataException("Invalid profile versions or missing stock requirement.");
        return new(Required("codename"),Required("soc"),Required("abi"),ba,da,major,true);
    }
}
