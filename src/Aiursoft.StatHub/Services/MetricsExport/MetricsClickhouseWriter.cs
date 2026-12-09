using Aiursoft.ClickhouseSdk;
using Aiursoft.ClickhouseSdk.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.StatHub.Services.MetricsExport;

public sealed class MetricsClickhouseWriter(IOptions<MetricsExportOptions> options)
{
    private readonly MetricsExportOptions _options = options.Value;
    private bool _initialized;

    public static string MapColumnType(Type clrType)
    {
        if (clrType == typeof(DateTime)) return "DateTime64(3, 'UTC')";
        if (clrType == typeof(double?)) return "Nullable(Float64)";
        if (clrType == typeof(long?)) return "Nullable(Int64)";
        if (clrType == typeof(int?)) return "Nullable(Int32)";
        return ClickhouseTypeMapper.MapClrTypeToChType(clrType);
    }

    public async Task WriteAsync(IReadOnlyList<MetricsSample> samples)
    {
        if (!_options.Enabled || samples.Count == 0) return;
        await using var context = new MetricsContext(_options);
        if (!_initialized)
        {
            var database = ClickhouseIdentifier.Quote(ClickhouseConnectionUtility.GetDatabaseName(_options.ConnectionString));
            await using var initializer = new MetricsContext(new ClickhouseOptions
            {
                Enabled = true,
                ConnectionString = ClickhouseConnectionUtility.GetInitConnectionString(_options.ConnectionString)
            });
            await initializer.ExecuteScalarAsync<object>($"CREATE DATABASE IF NOT EXISTS {database}");
            // ReplacingMergeTree plus FINAL gives immediate idempotence, including uncertain write results.
            var columns = typeof(MetricsSample).GetProperties().Select(property =>
                $"{ClickhouseIdentifier.Quote(property.Name)} {MapColumnType(property.PropertyType)}");
            var ttl = _options.RetentionDays > 0 ? $" TTL SampleTime + INTERVAL {_options.RetentionDays} DAY" : string.Empty;
            await context.ExecuteScalarAsync<object>($"""
                CREATE TABLE IF NOT EXISTS ServerMetrics ({string.Join(", ", columns)})
                ENGINE = ReplacingMergeTree()
                PARTITION BY toDate(SampleTime)
                ORDER BY (SampleTime, ClientId, SampleId){ttl}
                """);
            // CREATE IF NOT EXISTS leaves existing retention unchanged; update it on initialization too.
            if (_options.RetentionDays > 0)
                await context.ExecuteScalarAsync<object>($"ALTER TABLE ServerMetrics MODIFY TTL SampleTime + INTERVAL {_options.RetentionDays} DAY");
            // Additive evolution: historical/older-agent samples retain NULL pressure and GPU values.
            await context.ExecuteScalarAsync<object>("ALTER TABLE ServerMetrics ADD COLUMN IF NOT EXISTS PressureCpu Nullable(Float64), ADD COLUMN IF NOT EXISTS PressureMemory Nullable(Float64), ADD COLUMN IF NOT EXISTS PressureIo Nullable(Float64)");
            await context.ExecuteScalarAsync<object>("ALTER TABLE ServerMetrics ADD COLUMN IF NOT EXISTS GpuUtilization Nullable(Float64), ADD COLUMN IF NOT EXISTS GpuMemoryUsed Nullable(Int64), ADD COLUMN IF NOT EXISTS GpuMemoryTotal Nullable(Int64), ADD COLUMN IF NOT EXISTS GpuCount Nullable(Int32)");
            await context.ExecuteScalarAsync<object>("CREATE OR REPLACE VIEW ServerMetricsLatest AS SELECT * FROM ServerMetrics FINAL");
            _initialized = true;
        }

        foreach (var sample in samples) context.Samples.Add(sample);
        await context.SaveChangesAsync();
    }

    private sealed class MetricsContext : ClickhouseDbContext
    {
        public ClickhouseSet<MetricsSample> Samples { get; }

        public MetricsContext(ClickhouseOptions options) : base(options)
        {
            Samples = new ClickhouseSet<MetricsSample>(GetConnection, "ServerMetrics", sample => sample.ToRow());
        }

        public override Task SaveChangesAsync() => Samples.SaveChangesAsync();
    }
}
