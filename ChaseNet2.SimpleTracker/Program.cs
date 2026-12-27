using ChaseNet2.Session;
using ChaseNet2.Transport;
using Serilog;
using Serilog.Core;

Logger logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console()
    .CreateLogger();

Log.Logger = logger;

// The key stays here, and is new at every start. Each peer gets an invitation of its own, which works once.
var key = TicketKey.Generate();
Console.WriteLine("Type a peer's name to invite it.");
_ = Task.Run(() =>
{
    while (Console.ReadLine() is { } name)
    {
        var grant = key.Issue(name, TimeSpan.FromMinutes(10));
        Console.WriteLine($"Invitation for {name}, valid for 10 minutes: {Convert.ToBase64String(grant.SessionKey)}.{Convert.ToBase64String(grant.Ticket)}");
    }
});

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