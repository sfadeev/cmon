using System.Linq;
using CMon.Models.Ccu;
using CMon.Services;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace CMon.Tests.Services
{
    public class CcuEventLoggerTests
    {
        [Test]
        public void LogEvents_WithEvent_LogsStructuredPropertiesWithoutConcatenation()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 42,
                Type = "Arm",
                Partition = 2,
                Partitions = new[] { 1, 2 },
                Source = new ArmSource
                {
                    Type = "TouchMemory",
                    Key = "0102",
                    KeyName = "Vasya",
                    Phone = "+70000000000"
                },
                UserName = "operator",
                ErrorCode = 11,
                Number = 3
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Information));
            Assert.That(entry.GetProperty("EventId"), Is.EqualTo(42L));
            Assert.That(entry.GetProperty("EventType"), Is.EqualTo("Arm"));
            Assert.That(entry.GetProperty("EventNumber"), Is.EqualTo(3));
            Assert.That(entry.GetProperty("Partition"), Is.EqualTo(2));
            Assert.That(entry.GetProperty("SourceType"), Is.EqualTo("TouchMemory"));
            Assert.That(entry.GetProperty("SourceDescription"), Is.EqualTo("Ключ TouchMemory"));
            Assert.That(entry.GetProperty("SourceKey"), Is.EqualTo("0102"));
            Assert.That(entry.GetProperty("SourceKeyName"), Is.EqualTo("Vasya"));
            Assert.That(entry.GetProperty("SourcePhone"), Is.EqualTo("+70000000000"));
            Assert.That(entry.GetProperty("UserName"), Is.EqualTo("operator"));
            Assert.That(entry.GetProperty("ErrorCode"), Is.EqualTo(11));
            Assert.That(entry.GetProperty("ErrorDescription"), Is.EqualTo("Превышено максимально допустимое время обработки события."));
        }

        [Test]
        public void LogEvents_WithDuplicateId_LogsOnlyOnce()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);

            eventLogger.LogEvents(new[]
            {
                new Event { Id = 10, Type = "InputActive" },
                new Event { Id = 10, Type = "InputActive" }
            });
            eventLogger.LogEvents(new[]
            {
                new Event { Id = 10, Type = "InputActive" }
            });
            eventLogger.LogEvents(new[]
            {
                new Event { Id = 11, Type = "PowerFault" }
            });

            Assert.That(logger.Entries, Has.Count.EqualTo(2));
            Assert.That(logger.Entries.Select(x => x.GetProperty("EventId")), Is.EqualTo(new object[] { 10L, 11L }));
        }

        [Test]
        public void LogEvents_WhenCapacityExceeded_EvictsOldestIdsAndKeepsMemoryBounded()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger, capacity: 2);

            eventLogger.LogEvents(new[]
            {
                new Event { Id = 1, Type = "Test" },
                new Event { Id = 2, Type = "Test" },
                new Event { Id = 3, Type = "Test" }
            });

            Assert.That(logger.Entries, Has.Count.EqualTo(3));

            eventLogger.LogEvents(new[]
            {
                new Event { Id = 2, Type = "Test" },
                new Event { Id = 1, Type = "Test" }
            });

            Assert.That(logger.Entries, Has.Count.EqualTo(4));
            Assert.That(logger.Entries.Last().GetProperty("EventId"), Is.EqualTo(1L));
        }

        [Test]
        public void LogEvents_DoesNotMarkEventIdZeroAsSeen()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);

            eventLogger.LogEvents(new[]
            {
                new Event { Id = 0, Type = "Test" },
                new Event { Id = 0, Type = "Test" }
            });

            Assert.That(logger.Entries, Has.Count.EqualTo(2));
        }
    }
}
