using Aiursoft.CSTools.Services;
using Aiursoft.CSTools.Tools;
using Microsoft.Extensions.Logging;

namespace Aiursoft.StatHub.Client.Services.Stat;

public class ExpensiveProcessService(
    CommandService commandService,
    ILogger<ExpensiveProcessService> logger)
{
    public static readonly TimeSpan PsTimeout = TimeSpan.FromSeconds(5);

    private string _lastKnownProcess = "Unknown";

    public async Task<string> GetExpensiveProcessAsync()
    {
        try
        {
            // In docker, this will return the most expensive process of the host machine.
            var commandResult = await commandService.RunCommandAsync(
                "ps",
                "-eo cmd --sort=-%cpu",
                Path.GetTempPath(),
                timeout: PsTimeout,
                killTimeoutProcess: true);
            if (commandResult.code != 0)
            {
                logger.LogWarning("ps command failed with exit code {Code}; preserving last known process.", commandResult.code);
                return Volatile.Read(ref _lastKnownProcess);
            }

            var firstMeaningfulLine = commandResult.output
                .Split('\n')
                .Where(l => !l.StartsWith("CMD", StringComparison.InvariantCultureIgnoreCase))
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (string.IsNullOrWhiteSpace(firstMeaningfulLine))
            {
                return Volatile.Read(ref _lastKnownProcess);
            }

            var tokens = firstMeaningfulLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return Volatile.Read(ref _lastKnownProcess);
            }

            var process = tokens[0]
                .Split('/')
                .Last()
                .Split('.')
                .First()
                .SafeSubstring(16);
            if (!string.IsNullOrWhiteSpace(process))
            {
                Volatile.Write(ref _lastKnownProcess, process);
            }

            return Volatile.Read(ref _lastKnownProcess);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ps command timed out or failed; preserving last known process.");
            return Volatile.Read(ref _lastKnownProcess);
        }
    }
}
