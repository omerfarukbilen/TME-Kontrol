using Tme.Relay;

int port = 47900;
for (int i = 0; i < args.Length - 1; i++)
    if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p)) port = p;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

Console.WriteLine("TME Kontrol Relay");
var server = new RelayServer(port);
try { await server.RunAsync(cts.Token); }
catch (OperationCanceledException) { }
Console.WriteLine("Kapatıldı.");
