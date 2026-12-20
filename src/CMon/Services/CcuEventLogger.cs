using System;
using System.Collections.Generic;
using CMon.Models.Ccu;
using Microsoft.Extensions.Logging;

namespace CMon.Services
{
    /// <summary>
    /// Logs CCU events at Information level and suppresses duplicates by event ID.
    /// Deduplication uses a bounded process-local FIFO cache (<see cref="DefaultCapacity"/> IDs).
    /// The cache is not persisted: after an application restart, events still returned by CCU may be logged again.
    /// If more than <see cref="DefaultCapacity"/> distinct unacknowledged event IDs are returned, the oldest IDs are evicted
    /// and can be logged again; AckEvents is intentionally not called, so CCU queue state is unchanged.
    /// </summary>
    public class CcuEventLogger
    {
        public const int DefaultCapacity = 4096;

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
            var source = @event.Source;

            string sourceDescription = null;
            if (source?.Type != null)
            {
                Codes.ArmSourceTypes.TryGetValue(source.Type, out sourceDescription);
            }

            string errorDescription = null;
            if (@event.ErrorCode.HasValue)
            {
                Codes.ErrorCodes.TryGetValue(@event.ErrorCode.Value, out errorDescription);
            }

            _logger.LogInformation(
                "CCU event {EventId} received: {EventType}, number {EventNumber}, partition {Partition}, partitions {@Partitions}, source {SourceType}, source description {SourceDescription}, source key {SourceKey}, source key name {SourceKeyName}, source phone {SourcePhone}, user {UserName}, error code {ErrorCode}, error description {ErrorDescription}",
                @event.Id,
                @event.Type,
                @event.Number,
                @event.Partition,
                @event.Partitions,
                source?.Type,
                sourceDescription,
                source?.Key,
                source?.KeyName,
                source?.Phone,
                @event.UserName,
                @event.ErrorCode,
                errorDescription);
        }
    }
}
