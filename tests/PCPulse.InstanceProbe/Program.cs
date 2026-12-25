using PCPulse.Core.Platform;

// Не загружает Avalonia и не запускает PCPulse. Синхронно удерживает
// тот же механизм аренды, который используется в настоящей точке входа.
if (args.Length != 2 || args[1] is not ("probe" or "hold"))
    return 2;

using var lease = SingleInstanceLease.TryAcquire(args[0]);
Console.WriteLine(lease is null ? "busy" : "owned");
Console.Out.Flush();
if (lease is null)
    return 0;
if (args[1] == "hold")
    Console.ReadLine();
return 0;
