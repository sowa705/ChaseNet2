using ChaseNet2.Session;
using ChaseNet2.Transport;
using Serilog;
using Serilog.Core;

Logger logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console()
    .CreateLogger();

Log.Logger = logger;

// Whoever has the key may join. Pass one to keep it between runs.
var key = args.Length > 0 ? TicketKey.FromBase64(args[0]) : TicketKey.Generate();
if (args.Length == 0)
{
    Console.WriteLine($"Key for the peers: {key.ToBase64()}");
}

ConnectionManager cm = new ConnectionManager(2137);
cm.Settings.TicketKey = key;
SessionTracker st = new SessionTracker();
cm.AttachHandler(st);

st.SessionName = "TrackerSession";

int counter = 0;
while (true)
{
    if (counter % 30 == 0)
    {
        Console.WriteLine($"Host statistics: {cm.Statistics}");
    }

    await Task.Delay(100);
    await cm.Update();
    counter++;
}