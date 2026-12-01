using System.Text;
namespace RomForge.Core;

// Decode bounded NUL-terminated names, reuse identical offsets, and bound
// aggregate retained text even when names overlap within the string table.
internal sealed class ElfStringTable(byte[] bytes,int maxNameBytes,bool ascii=false)
{
    private const long MaxDecodedBytes=32L*1024*1024;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private readonly Dictionary<int,string> names=new();
    private long decodedBytes;
    internal string Get(ulong offset,bool allowEmpty=false)
    {
        if(offset>=(ulong)bytes.Length)throw new InvalidDataException("ELF string offset outside table.");
        int start=(int)offset;
        if(!names.TryGetValue(start,out var value))
        {
            var available=bytes.AsSpan(start,Math.Min(bytes.Length-start,maxNameBytes+1));
            int end=available.IndexOf((byte)0);
            if(end<0)throw new InvalidDataException("Unterminated or oversized ELF string.");
            var text=available[..end];
            int chars;
            try
            {
                chars=ascii?text.Length:StrictUtf8.GetCharCount(text);
                if(2L*chars>MaxDecodedBytes-decodedBytes)
                    throw new InvalidDataException("ELF decoded string budget exceeded.");
                value=ascii?Encoding.ASCII.GetString(text):StrictUtf8.GetString(text);
            }
            catch(DecoderFallbackException e)
            {
                throw new InvalidDataException("Invalid UTF-8 in ELF string table.",e);
            }
            names.Add(start,value);decodedBytes+=2L*chars;
        }
        if(!allowEmpty&&value.Length==0)throw new InvalidDataException("Empty ELF string.");
        return value;
    }
}
