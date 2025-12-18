using System.Net.Http.Json;
using System.Text.Json;

namespace Sensor;

record MeasurementDto(
    Guid SensorId,
    double? Temperature,
    double? Humidity,
    bool? Light,
    DateTime? Timestamp
);

static class QueueStore
{
    public static void Append(string path, MeasurementDto dto)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        File.AppendAllText(path, JsonSerializer.Serialize(dto) + Environment.NewLine);
    }

    public static List<MeasurementDto> ReadAll(string path)
    {
        var list = new List<MeasurementDto>();
        if (!File.Exists(path)) return list;

        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var dto = JsonSerializer.Deserialize<MeasurementDto>(line);
                if (dto != null) list.Add(dto);
            }
            catch { }
        }

        return list;
    }

    public static void Clear(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

static class Args
{
    public static string? TryGet(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals($"--{name}", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    public static string Get(string[] args, string name, string fallback)
        => TryGet(args, name) ?? fallback;

    public static int GetInt(string[] args, string name, int fallback)
        => int.TryParse(TryGet(args, name), out var v) ? v : fallback;
}

class Program
{
    static async Task<bool> PostMeasurementAsync(HttpClient http, string baseUrl, MeasurementDto dto, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/api/Measurements";

        try
        {
            using var resp = await http.PostAsJsonAsync(url, dto, ct);
            if (resp.IsSuccessStatusCode) return true;

            var body = await resp.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"[ПОМИЛКА POST] {(int)resp.StatusCode} {resp.ReasonPhrase} :: {body}");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ВИКЛЮЧЕННЯ POST] {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    static async Task FlushQueueAsync(HttpClient http, string baseUrl, string queuePath, CancellationToken ct)
    {
        var queued = QueueStore.ReadAll(queuePath);
        if (queued.Count == 0) return;

        Console.WriteLine($"[ВІДПРАВКА ЧЕРГИ] У черзі {queued.Count} вимірювань...");
        foreach (var item in queued)
        {
            var ok = await PostMeasurementAsync(http, baseUrl, item, ct);
            if (!ok)
            {
                Console.WriteLine("[ВІДПРАВКА ЧЕРГИ] Не вдалося — черга збережена");
                return;
            }
        }

        QueueStore.Clear(queuePath);
        Console.WriteLine("[ВІДПРАВКА ЧЕРГИ] Готово — чергу очищено");
    }

    static Task InputLoopAsync(Func<string, Task> onCommand, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var line = Console.ReadLine();
                if (line == null) continue;
                await onCommand(line);
            }
        }, ct);
    }

    static async Task Main(string[] args)
    {
        var baseUrl = Args.Get(args, "base-url", "https://localhost:7082");
        var sensorId = Guid.Parse(Args.Get(args, "sensor-id", "848e438b-cca1-41e2-8f62-ed15cde05926"));
        var intervalSec = Args.GetInt(args, "interval", 5);
        var queuePath = Args.Get(args, "queue", Path.Combine(AppContext.BaseDirectory, "queue", "queue.jsonl"));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var rnd = new Random();
        var light = true;

        Console.WriteLine("Sensor CLI (авто температура/вологість, ручний стан світла)");
        Console.WriteLine($"BaseUrl : {baseUrl}");
        Console.WriteLine($"SensorId: {sensorId}");
        Console.WriteLine($"Інтервал: {intervalSec} с");
        Console.WriteLine();

        // потік введення команд
        var inputTask = InputLoopAsync(async (cmd) =>
        {
            cmd = (cmd ?? "").Trim().ToLowerInvariant();

            if (cmd is "q" or "quit" or "exit")
            {
                cts.Cancel();
                return;
            }

            bool? newLight = cmd switch
            {
                "on" or "1" or "true" => true,
                "off" or "0" or "false" => false,
                "t" or "toggle" => !light,
                _ => null
            };

            if (cmd is "s" or "status")
            {
                var count = QueueStore.ReadAll(queuePath).Count;
                Console.WriteLine($"[СТАН] Light={light} Черга={count}");
                return;
            }

            if (newLight is null)
            {
                Console.WriteLine("Команду не розпізнано. Використай: on/off/toggle/status/q");
                return;
            }

            var old = light;
            light = newLight.Value;
            Console.WriteLine($"[СВІТЛО] {old} -> {light}");

            if (light)
                await FlushQueueAsync(http, baseUrl, queuePath, cts.Token);

        }, cts.Token);

        while (!cts.IsCancellationRequested)
        {
            var temperature = Math.Round(18 + rnd.NextDouble() * 12, 1); 
            var humidity = Math.Round(30 + rnd.NextDouble() * 50, 1);   

            var dto = new MeasurementDto(
                SensorId: sensorId,
                Temperature: temperature,
                Humidity: humidity,
                Light: light,
                Timestamp: DateTime.UtcNow
            );

            if (!light)
            {
                QueueStore.Append(queuePath, dto);
                Console.WriteLine($"[У ЧЕРГУ] t={temperature} h={humidity} light={light}");
            }
            else
            {
                await FlushQueueAsync(http, baseUrl, queuePath, cts.Token);

                var ok = await PostMeasurementAsync(http, baseUrl, dto, cts.Token);
                Console.WriteLine(ok
                    ? $"[POST УСПІХ] t={temperature} h={humidity} light={light}"
                    : $"[POST НЕВДАЛО] t={temperature} h={humidity} light={light}");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(intervalSec), cts.Token); } catch { }
        }

        try { await inputTask; } catch { }
        Console.WriteLine("Зупинено.");
    }
}
