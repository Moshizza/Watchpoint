using Watchpoint.Ctl;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
return await CtlApp.RunAsync(args, new CtlConsole(Console.Out, Console.Error, CtlConsole.AskHidden), stop.Token).ConfigureAwait(false);
