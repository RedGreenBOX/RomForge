namespace RomForge.Core;

// Reject oversized encoded evidence before allocating decoded arrays.
internal static class WorkspaceEncoding
{
    internal static byte[] Hex(string? value,int maximum)
    {
        if(value==null||value.Length>2*maximum||(value.Length&1)!=0)
            throw new InvalidDataException("Invalid or oversized hexadecimal metadata.");
        try{return Convert.FromHexString(value);}
        catch(FormatException error){throw new InvalidDataException("Invalid hexadecimal metadata.",error);}
    }
    internal static byte[] Base64(string? value,int maximum)
    {
        if(value==null||value.Length>4*((maximum+2)/3))
            throw new InvalidDataException("Invalid or oversized base64 metadata.");
        try
        {
            byte[] data=Convert.FromBase64String(value);
            if(data.Length>maximum)throw new InvalidDataException("Decoded metadata exceeds limit.");
            return data;
        }
        catch(FormatException error){throw new InvalidDataException("Invalid base64 metadata.",error);}
    }
    internal static void ValidateAttributes(IReadOnlyList<WorkspaceXattr> attributes,int countLimit)
    {
        if(attributes.Count>countLimit)throw new NotSupportedException("Too many xattrs.");
        long total=0;
        foreach(var attr in attributes)
        {
            if(attr==null||attr.NameHex==null||attr.ValueBase64==null||
                attr.NameHex.Length>510||attr.ValueBase64.Length>5464)
                throw new InvalidDataException("Invalid or oversized xattr evidence.");
            total+=attr.NameHex.Length+(long)attr.ValueBase64.Length;
            if(total>16384)throw new InvalidDataException("Encoded xattr evidence exceeds per-inode budget.");
        }
    }
}
