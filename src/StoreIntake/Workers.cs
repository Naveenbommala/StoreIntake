using System.Text.Json;

namespace StoreIntake;

public sealed class ReplayState
{
    private string status = "pending";
    public string Status => Volatile.Read(ref status);
    public void Set(string value) => Volatile.Write(ref status, value);
}

public sealed class IntakeWorker(IntakeService intake, IConfiguration config, ReplayState state,
    ILogger<IntakeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        state.Set("running");
        try
        {
            var path = config["Intake:Messages"] ?? Path.Combine(AppContext.BaseDirectory, "data", "order-messages.json");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, stoppingToken));
            var messages = doc.RootElement.EnumerateArray().Select(e => e.GetRawText()).ToArray();
            void Process(string raw)
            {
                var result = intake.ProcessJson(raw);
                logger.LogInformation("Intake {MessageId}: {Status} {Reasons}", result.MessageId, result.Status,
                    string.Join(", ", result.Decision?.Reasons ?? result.Errors));
            }
            // Default fixture preserves arrival order. Parallel mode deliberately has no FIFO guarantee.
            if (config.GetValue<bool>("Intake:ParallelReplay"))
                await Parallel.ForEachAsync(messages, stoppingToken, (raw, _) => { Process(raw); return ValueTask.CompletedTask; });
            else
                foreach (var raw in messages) { stoppingToken.ThrowIfCancellationRequested(); Process(raw); }
            state.Set("completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { state.Set("cancelled"); }
        catch (Exception ex) { state.Set("failed"); logger.LogError(ex, "Replay failed"); throw; }
    }
}

public sealed class DecisionWorker(IntakeService intake, ILogger<DecisionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var decision in intake.Output.ReadAllAsync(stoppingToken))
            logger.LogInformation("Published {Event}", JsonSerializer.Serialize(decision, JsonData.Options));
    }
}
