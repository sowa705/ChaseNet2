using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ChaseNet2.FileTransfer;
using ChaseNet2.Session;
using ChaseNet2.Transport;
using Mono.Nat;
using Serilog;
using Serilog.Core;

public class Program
{
    static ConnectionManager Manager;
    static SessionClient Client;
    public static async Task Main(string[] args)
    {
        // <tracker address:port> <invitation from the tracker> Host <file> | Client
        InitLogger();
        await InitNetwork(args[0], args[1]);

        if (args[2] == "Host")
        {
            FileHost host = new FileHost(args[3]);

            Manager.AttachHandler(host);

            while (true)
            {
                await Task.Delay(5000);
                Log.Information("Stats: {0}",Manager.Statistics.ToString());
            }
        }

        if (args[2] == "Client")
        {
            FileClient client = new FileClient();
            Manager.AttachHandler(client);

            while (true)
            {
                Console.Write("Command>");
                var cmd = Console.ReadLine();

                if (cmd.StartsWith("list"))
                {
                    foreach (var file in client.DiscoveredFiles)
                    {
                        Console.WriteLine("File: {0} - {1}", file.Item2.FileName, file.Item1.ConnectionId);
                    }
                }

                if (cmd.StartsWith("download"))
                {
                    var filename = cmd.Split(' ')[1];
                    var dest = cmd.Split(' ')[2];

                    var file = client.DiscoveredFiles.FirstOrDefault(x => x.Item2.FileName == filename);

                    client.StartTransfer(file.Item2, dest);
                }
            }
        }
    }
    private static async Task InitNetwork(string trackerEP, string invitation)
    {
        Manager = new ConnectionManager();
        await Manager.Update();

        var parts = invitation.Split('.');
        var trackerConnection = Manager.CreateConnection(IPEndPoint.Parse(trackerEP),
            new ConnectionGrant(Convert.FromBase64String(parts[0]), Convert.FromBase64String(parts[1])));

        Client = new SessionClient("TrackerSession", Manager, trackerConnection);

        // Register types
        Manager.Serializer.RegisterType<FileSpec>();
        Manager.Serializer.RegisterType<FilePartSpec>();
        Manager.Serializer.RegisterType<FilePartRequest>();
        Manager.Serializer.RegisterType<FilePartResponse>();
        Manager.Settings.TargetUpdateRate = 50;
        // the network thread keeps connections alive; handlers run on this dispatch loop
        Manager.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                Manager.Dispatch();
                await Task.Delay(1000 / 50);
            }
        });

        Client.Connect();

        if (Client.State != SessionClientState.Connected)
        {
            Log.Fatal("Failed to connect to tracker");
        }
    }

    private static void InitLogger()
    {
        if (Debugger.IsAttached)
        {
            Logger logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Console()
                .CreateLogger();
            Log.Logger = logger;
        }
        else
        {
            Logger logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Console()
                .CreateLogger();
            Log.Logger = logger;
        }
    }

    private static async Task CreateSpec(string[] args)
    {
        var spec = await FileSpec.Create(args[1]);
        var serialized = JsonSerializer.Serialize(spec, new JsonSerializerOptions { WriteIndented = true });
        var filename = spec.FileName + ".spec";
        await File.WriteAllTextAsync(filename, serialized);
    }
}