using System.Text;
using System.Text.Json;

namespace RomForge.App;

// Full operation reports are kept in a private temporary file, with only a
// bounded UTF-8 prefix in memory. The owner must dispose when replacing it.
internal sealed class ReportOutput:IDisposable
{
    internal const int PreviewLimit=128*1024;
    private const string Suffix="\n… (предпросмотр ограничен)";
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    private readonly FileStream full;
    internal string Preview{get;}
    internal bool Truncated{get;}
    internal long Bytes{get;}
    private ReportOutput(FileStream full,string preview,bool truncated)
    {this.full=full;Preview=preview;Truncated=truncated;Bytes=full.Length;}

    private static string Decode(byte[] buffer,int count,bool truncated)
    {
        if(!truncated)return Encoding.UTF8.GetString(buffer,0,count);
        // Keep only complete UTF-8 characters at the truncation boundary.
        var decoder=Encoding.UTF8.GetDecoder();
        char[] chars=new char[Encoding.UTF8.GetMaxCharCount(count)];
        int written=decoder.GetChars(buffer,0,count,chars,0,false);
        return new string(chars,0,written)+Suffix;
    }
    internal static async Task<ReportOutput> CreateAsync(object value,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path=Path.Combine(Path.GetTempPath(),"RomForge-report-"+Guid.NewGuid().ToString("N")+".json");
        var file=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,
            FileOptions.Asynchronous|FileOptions.DeleteOnClose|FileOptions.SequentialScan);
        try
        {
            await JsonSerializer.SerializeAsync(file,value,Json,token).ConfigureAwait(false);
            await file.FlushAsync(token).ConfigureAwait(false);
            file.Position=0;
            int count=(int)Math.Min(file.Length,PreviewLimit);
            byte[] buffer=new byte[count];
            await file.ReadExactlyAsync(buffer.AsMemory(),token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            bool truncated=file.Length>count;
            return new(file,Decode(buffer,count,truncated),truncated);
        }
        catch{file.Dispose();throw;}
    }
    internal async Task SaveAsync(string path,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        path=Path.GetFullPath(path);
        string temporary=path+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            full.Position=0;
            await using(var target=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
            {
                created=true;
                await full.CopyToAsync(target,65536,token).ConfigureAwait(false);
                await target.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary,path,true);created=false;
        }
        finally{if(created)File.Delete(temporary);}
    }
    internal static string PreviewOnly(object value,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var sink=new PrefixStream(token);
        JsonSerializer.Serialize(sink,value,Json);
        token.ThrowIfCancellationRequested();
        return Decode(sink.Buffer,sink.Count,sink.Truncated);
    }
    public void Dispose()=>full.Dispose();

    // Do not materialize the complete JSON string for preview-only pages.
    private sealed class PrefixStream(CancellationToken token):Stream
    {
        internal byte[] Buffer{get;}=new byte[PreviewLimit];
        internal int Count{get;private set;}
        internal bool Truncated{get;private set;}
        public override bool CanRead=>false;
        public override bool CanSeek=>false;
        public override bool CanWrite=>true;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>token.ThrowIfCancellationRequested();
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int take=Math.Min(buffer.Length,Buffer.Length-Count);
            buffer[..take].CopyTo(Buffer.AsSpan(Count));
            Count+=take;if(take!=buffer.Length)Truncated=true;
        }
    }
}
