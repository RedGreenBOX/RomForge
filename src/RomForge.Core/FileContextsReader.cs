namespace RomForge.Core;
public sealed record FileContextRule(int Line,string Pattern,string? FileType,string Context);
public static class FileContextsReader
{
    // Preserve order and pattern literally. Android PCRE semantics must not be approximated with .NET regex.
    public static IReadOnlyList<FileContextRule> Read(TextReader reader)
    {
        var results=new List<FileContextRule>();string? line;int number=0;
        while((line=reader.ReadLine())!=null)
        {
            if(++number>250000||line.Length>32768)throw new InvalidDataException("File contexts limit exceeded.");
            string trimmed=line.Trim();if(trimmed.Length==0||trimmed.StartsWith('#'))continue;
            var parts=new List<string>();var current=new System.Text.StringBuilder();
            bool escape=false;
            foreach(char ch in trimmed)
            {
                if(char.IsWhiteSpace(ch)&&!escape)
                {if(current.Length>0){parts.Add(current.ToString());current.Clear();}}
                else current.Append(ch);
                if(ch=='\\'&&!escape)escape=true;else escape=false;
            }
            if(current.Length>0)parts.Add(current.ToString());
            if(escape||parts.Count is <2 or >3)throw new InvalidDataException($"Invalid file contexts line {number}.");
            string? type=parts.Count==3?parts[1]:null;string context=parts[^1];
            if(type!=null&&type is not ("--" or "-d" or "-c" or "-b" or "-s" or "-l" or "-p"))
                throw new InvalidDataException("Unknown file type.");
            if(context!="<<none>>"&&(context.Split(':').Length<4||context.Any(char.IsWhiteSpace)))
                throw new InvalidDataException("Invalid SELinux context.");
            results.Add(new(number,parts[0],type,context));
        }
        return results.AsReadOnly();
    }
}
