namespace RomForge.App;

// Owner calls Begin, Cancel and Dispose on the dispatcher only. Worker delegates
// receive a token and captured non-UI values; the caller awaits before disposal.
internal sealed class UiOperation
{
    private Scope? current;
    internal bool IsRunning=>current!=null;
    internal bool CanCancel=>current!=null&&!current.Token.IsCancellationRequested;
    internal Scope Begin()
    {
        if(current!=null)throw new InvalidOperationException("An operation is already running.");
        return current=new Scope(this);
    }
    internal void Cancel()
    {
        if(CanCancel)current!.Cancel();
    }
    internal sealed class Scope:IDisposable
    {
        private readonly UiOperation owner;
        private readonly CancellationTokenSource source=new();
        private bool disposed;
        internal CancellationToken Token{get;}
        internal Scope(UiOperation owner){this.owner=owner;Token=source.Token;}
        internal void Cancel()=>source.Cancel();
        internal Task<T> Run<T>(Func<CancellationToken,T> work)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            return Task.Run(()=>work(Token),Token);
        }
        internal Task<T> RunAsync<T>(Func<CancellationToken,Task<T>> work)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            return Task.Run(()=>work(Token),Token);
        }
        public void Dispose()
        {
            if(disposed)return;
            disposed=true;
            if(ReferenceEquals(owner.current,this))owner.current=null;
            source.Dispose();
        }
    }
}
