using RomForge.App;
internal static class UiOperationChecks
{
    private static void Check(bool value){if(!value)throw new Exception("UI operation lifecycle assertion failed.");}
    internal static async Task Run()
    {
        var gate=new UiOperation();
        Check(!gate.IsRunning&&!gate.CanCancel);gate.Cancel();
        using(var scope=gate.Begin())
        {
            Check(gate.IsRunning&&gate.CanCancel);
            try{gate.Begin();throw new Exception("Reentry accepted.");}catch(InvalidOperationException){}
            Check(await scope.Run(t=>{t.ThrowIfCancellationRequested();return 42;})==42);
            Check(await scope.RunAsync(async t=>{await Task.Yield();t.ThrowIfCancellationRequested();return 43;})==43);
            var entered=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task=scope.RunAsync(async token=>
            {
                entered.SetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan,token);
                return false;
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            gate.Cancel();gate.Cancel();
            Check(gate.IsRunning&&!gate.CanCancel);
            try{await task;throw new Exception("Cancellation ignored.");}catch(OperationCanceledException){}
            try{await scope.Run(t=>1);throw new Exception("Canceled scope ran.");}catch(OperationCanceledException){}
        }
        Check(!gate.IsRunning&&!gate.CanCancel);
        var old=gate.Begin();old.Dispose();
        using(var next=gate.Begin())
        {
            old.Dispose();Check(gate.IsRunning&&gate.CanCancel);
            try{await old.Run(t=>1);throw new Exception("Disposed scope ran.");}catch(ObjectDisposedException){}
            try{await next.Run<int>(t=>throw new IOException("fixture"));throw new Exception("Error swallowed.");}catch(IOException){}
            Check(gate.IsRunning);
        }
        Check(!gate.IsRunning);
        Console.WriteLine("Shared UI worker: result, async result, reentry, cancellation, errors, disposal and reuse verified.");
    }
}
