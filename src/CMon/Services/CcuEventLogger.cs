using System;
using System.Collections.Generic;
using System.Text;
using CMon.Models.Ccu;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace CMon.Services
{
    /// <summary>
    /// Logs CCU events at Warning level and suppresses duplicates by event ID.
    /// Deduplication uses a bounded process-local FIFO cache (<see cref="DefaultCapacity"/> IDs).
    /// The cache is not persisted: after an application restart, events still returned by CCU may be logged again.
    /// If more than <see cref="DefaultCapacity"/> distinct unacknowledged event IDs are returned, the oldest IDs are evicted
    /// and can be logged again; AckEvents is intentionally not called, so CCU queue state is unchanged.
    /// </summary>
    public class CcuEventLogger
    {
        public const int DefaultCapacity = 4096;

        private static readonly ISet<string> EmptyExpectedFields = new HashSet<string>(StringComparer.Ordinal);

        private readonly ILogger<CcuEventLogger> _logger;
        private readonly int _capacity;
        private readonly HashSet<long> _seenIds = new HashSet<long>();
        private readonly Queue<long> _seenOrder = new Queue<long>();
        private readonly object _sync = new object();

        public CcuEventLogger(ILogger<CcuEventLogger> logger)
            : this(logger, DefaultCapacity)
        {
        }

        public CcuEventLogger(ILogger<CcuEventLogger> logger, int capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));

            _logger = logger;
            _capacity = capacity;
        }

        public void LogEvents(Event[] events)
        {
            if (events == null)
            {
                return;
            }

            foreach (var @event in events)
            {
                if (@event == null)
                {
                    continue;
                }

                if (@event.Id != 0 && !TryMarkSeen(@event.Id))
                {
                    continue;
                }

                LogEvent(@event);
            }
        }

        private bool TryMarkSeen(long eventId)
        {
            lock (_sync)
            {
                if (_seenIds.Contains(eventId))
                {
                    return false;
                }

                _seenIds.Add(eventId);
                _seenOrder.Enqueue(eventId);

                while (_seenOrder.Count > _capacity)
                {
                    var expired = _seenOrder.Dequeue();
                    _seenIds.Remove(expired);
                }

                return true;
            }
        }

        private void LogEvent(Event @event)
        {
            var fields = new List<LogField>();
            ISet<string> expectedFields = null;

            switch (ParseEventType(@event.Type))
            {
                case EventType.InputActive:
                case EventType.InputPassive:
                    expectedFields = Expected(nameof(Event.Number), nameof(Event.Partitions));
                    AddIfNotNull(fields, "EventNumber", "number", @event.Number);
                    AddIfNotNull(fields, "Partitions", "partitions", @event.Partitions, destructure: true);
                    break;

                case EventType.Arm:
                case EventType.Disarm:
                case EventType.Protect:
                    expectedFields = Expected(nameof(Event.Partition), nameof(Event.Source));
                    AddIfNotNull(fields, "Partition", "partition", @event.Partition);
                    AddSourceFields(fields, @event.Source);
                    break;

                case EventType.ProfileApplied:
                    expectedFields = Expected(nameof(Event.Number));
                    AddIfNotNull(fields, "EventNumber", "number", @event.Number);
                    break;

                case EventType.ExtRuntimeError:
                    expectedFields = Expected(nameof(Event.ErrorCode));
                    AddErrorFields(fields, @event.ErrorCode);
                    break;

                // These events only have ID and Type according to the CCU JSON API.
                case EventType.PowerRecovery:
                case EventType.PowerFault:
                case EventType.BatteryLow1:
                case EventType.BatteryLow2:
                case EventType.BalanceLow:
                case EventType.TempLow:
                case EventType.TempNormal:
                case EventType.TempHigh:
                case EventType.CaseOpen:
                case EventType.Test:
                case EventType.Info:
                case EventType.DeviceOn:
                case EventType.DeviceRestart:
                case EventType.FirmwareUpgrade:
                case EventType.NewGateRecords:
                    expectedFields = EmptyExpectedFields;
                    break;

                default:
                    // Unknown event type (or an enum value added without a dedicated mapping):
                    // log every non-null modeled field so new events are not silently dropped.
                    AddUnexpectedFields(fields, @event, null);
                    break;
            }

            if (expectedFields != null)
            {
                // A known event type may still carry unexpected non-null fields from a newer firmware.
                AddUnexpectedFields(fields, @event, expectedFields);
            }

            AddAdditionalData(fields, "AdditionalData", "additional data", @event.AdditionalData);

            WriteLog(@event, fields);
        }

        private static EventType? ParseEventType(string type)
        {
            if (string.IsNullOrWhiteSpace(type))
            {
                return null;
            }

            if (!Enum.TryParse<EventType>(type, ignoreCase: false, out var eventType))
            {
                return null;
            }

            return Enum.IsDefined(typeof(EventType), eventType) ? eventType : (EventType?)null;
        }

        private static ISet<string> Expected(params string[] names)
        {
            return new HashSet<string>(names, StringComparer.Ordinal);
        }

        private static void AddUnexpectedFields(List<LogField> fields, Event @event, ISet<string> expectedFields)
        {
            if (IsUnexpected(expectedFields, nameof(Event.Number)))
            {
                AddIfNotNull(fields, "EventNumber", "number", @event.Number);
            }

            if (IsUnexpected(expectedFields, nameof(Event.Partitions)))
            {
                AddIfNotNull(fields, "Partitions", "partitions", @event.Partitions, destructure: true);
            }

            if (IsUnexpected(expectedFields, nameof(Event.Partition)))
            {
                AddIfNotNull(fields, "Partition", "partition", @event.Partition);
            }

            if (IsUnexpected(expectedFields, nameof(Event.Source)))
            {
                AddSourceFields(fields, @event.Source);
            }

            if (IsUnexpected(expectedFields, nameof(Event.ErrorCode)))
            {
                AddErrorFields(fields, @event.ErrorCode);
            }
        }

        private static bool IsUnexpected(ISet<string> expectedFields, string fieldName)
        {
            return expectedFields == null || !expectedFields.Contains(fieldName);
        }

        private static void AddSourceFields(List<LogField> fields, ArmSource source)
        {
            if (source == null)
            {
                return;
            }

            AddIfNotNull(fields, "SourceType", "source", source.Type);

            if (source.Type != null && Codes.ArmSourceTypes.TryGetValue(source.Type, out var sourceDescription))
            {
                AddIfNotNull(fields, "SourceDescription", "source description", sourceDescription);
            }

            AddIfNotNull(fields, "SourceKey", "source key", source.Key);
            AddIfNotNull(fields, "SourceKeyName", "source key name", source.KeyName);
            AddIfNotNull(fields, "SourcePhone", "source phone", source.Phone);
            AddIfNotNull(fields, "UserName", "user", source.UserName);

            AddAdditionalData(fields, "SourceAdditionalData", "source additional data", source.AdditionalData);
        }

        private static void AddErrorFields(List<LogField> fields, int? errorCode)
        {
            if (!errorCode.HasValue)
            {
                return;
            }

            fields.Add(new LogField("ErrorCode", "error code", errorCode.Value));

            if (Codes.ErrorCodes.TryGetValue(errorCode.Value, out var errorDescription))
            {
                fields.Add(new LogField("ErrorDescription", "error description", errorDescription));
            }
        }

        private static void AddAdditionalData(
            List<LogField> fields,
            string name,
            string label,
            IDictionary<string, JToken> additionalData)
        {
            if (additionalData == null || additionalData.Count == 0)
            {
                return;
            }

            fields.Add(new LogField(name, label, additionalData, destructure: true));
        }

        private static void AddIfNotNull(
            List<LogField> fields,
            string name,
            string label,
            object value,
            bool destructure = false)
        {
            if (value == null)
            {
                return;
            }

            fields.Add(new LogField(name, label, value, destructure));
        }

        private void WriteLog(Event @event, IReadOnlyList<LogField> fields)
        {
            var template = new StringBuilder("CCU event {EventId} received: {EventType}");
            var args = new List<object>(fields.Count + 2)
            {
                @event.Id,
                @event.Type
            };

            foreach (var field in fields)
            {
                template.Append(", ").Append(field.Label).Append(" {");
                if (field.Destructure)
                {
                    template.Append('@');
                }

                template.Append(field.Name).Append('}');
                args.Add(field.Value);
            }

            _logger.LogWarning(template.ToString(), args.ToArray());
        }

        private sealed class LogField
        {
            public LogField(string name, string label, object value, bool destructure = false)
            {
                Name = name;
                Label = label;
                Value = value;
                Destructure = destructure;
            }

            public string Name { get; }

            public string Label { get; }

            public object Value { get; }

            public bool Destructure { get; }
        }
    }
}
