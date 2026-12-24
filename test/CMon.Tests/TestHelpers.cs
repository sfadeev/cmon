using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Prometheus.Client;
using Prometheus.Client.Collectors;
using Prometheus.Client.MetricsWriter;

namespace CMon.Tests
{
    internal sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }

    internal sealed class TestLogger<T> : ILogger<T>
    {
        private readonly object _sync = new object();

        public List<LogEntry> Entries { get; } = new List<LogEntry>();

        public IDisposable BeginScope<TState>(TState state)
        {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter)
        {
            var properties = new List<KeyValuePair<string, object>>();

            if (state is IEnumerable<KeyValuePair<string, object>> pairs)
            {
                properties.AddRange(pairs);
            }

            lock (_sync)
            {
                Entries.Add(new LogEntry(
                    logLevel,
                    exception,
                    formatter(state, exception),
                    properties));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new NullScope();

            public void Dispose()
            {
            }
        }
    }

    internal sealed class LogEntry
    {
        public LogEntry(
            LogLevel level,
            Exception exception,
            string message,
            IReadOnlyList<KeyValuePair<string, object>> properties)
        {
            Level = level;
            Exception = exception;
            Message = message;
            Properties = properties;
        }

        public LogLevel Level { get; }

        public Exception Exception { get; }

        public string Message { get; }

        public IReadOnlyList<KeyValuePair<string, object>> Properties { get; }

        public object GetProperty(string name)
        {
            foreach (var property in Properties)
            {
                if (property.Key == name || property.Key == "@" + name)
                {
                    return property.Value;
                }
            }

            return null;
        }

        public bool HasProperty(string name)
        {
            foreach (var property in Properties)
            {
                if (property.Key == name || property.Key == "@" + name)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal sealed class CapturingMetricsWriter : IMetricsWriter, ISampleWriter, ILabelWriter
    {
        private string _metricName;
        private string _sampleName;
        private Dictionary<string, string> _labels = new Dictionary<string, string>();

        public List<CapturedSample> Samples { get; } = new List<CapturedSample>();

        public Dictionary<string, MetricType> MetricTypes { get; } = new Dictionary<string, MetricType>();

        public IMetricsWriter StartMetric(string name)
        {
            _metricName = name;
            return this;
        }

        public IMetricsWriter WriteHelp(string help)
        {
            return this;
        }

        public IMetricsWriter WriteType(MetricType type)
        {
            MetricTypes[_metricName] = type;
            return this;
        }

        public ISampleWriter StartSample(string name)
        {
            _sampleName = name;
            _labels = new Dictionary<string, string>();
            return this;
        }

        public ISampleWriter WriteValue(double value)
        {
            Samples.Add(new CapturedSample(_metricName, _sampleName, _labels, value));
            return this;
        }

        public ISampleWriter WriteTimestamp(long timestamp)
        {
            return this;
        }

        public IMetricsWriter EndSample()
        {
            return this;
        }

        public IMetricsWriter EndMetric()
        {
            return this;
        }

        public ILabelWriter StartLabels()
        {
            return this;
        }

        public ILabelWriter WriteLabel(string name, string value)
        {
            _labels[name] = value;
            return this;
        }

        public ISampleWriter EndLabels()
        {
            return this;
        }

        public Task CloseWriterAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    internal sealed class CapturedSample
    {
        public CapturedSample(
            string metricName,
            string sampleName,
            IReadOnlyDictionary<string, string> labels,
            double value)
        {
            MetricName = metricName;
            SampleName = sampleName;
            Labels = labels;
            Value = value;
        }

        public string MetricName { get; }

        public string SampleName { get; }

        public IReadOnlyDictionary<string, string> Labels { get; }

        public double Value { get; }
    }

    internal static class MetricsTestHelper
    {
        public static async Task<(IReadOnlyList<CapturedSample> Samples, IReadOnlyDictionary<string, MetricType> Types)> CollectAsync(
            CollectorRegistry registry)
        {
            var writer = new CapturingMetricsWriter();
            await registry.CollectToAsync(writer, CancellationToken.None);
            return (writer.Samples, writer.MetricTypes);
        }

        public static CapturedSample Find(
            this IEnumerable<CapturedSample> samples,
            string sampleName,
            params (string Name, string Value)[] labels)
        {
            return samples.LastOrDefault(sample =>
                sample.SampleName == sampleName
                && labels.All(label =>
                    sample.Labels.TryGetValue(label.Name, out var value)
                    && value == label.Value));
        }

        public static CapturedSample FindByMetric(
            this IEnumerable<CapturedSample> samples,
            string metricName,
            params (string Name, string Value)[] labels)
        {
            return samples.LastOrDefault(sample =>
                sample.MetricName == metricName
                && labels.All(label =>
                    sample.Labels.TryGetValue(label.Name, out var value)
                    && value == label.Value));
        }
    }
}
