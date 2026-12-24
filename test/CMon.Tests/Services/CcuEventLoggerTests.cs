using System.Collections.Generic;
using System.Linq;
using CMon.Models.Ccu;
using CMon.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CMon.Tests.Services
{
    public class CcuEventLoggerTests
    {
        [Test]
        public void LogEvents_ArmWithTouchMemorySource_LogsOnlyPopulatedFields()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 42,
                Type = "Arm",
                Partition = 2,
                Source = new ArmSource
                {
                    Type = "TouchMemory",
                    Key = "0102",
                    KeyName = "Vasya"
                }
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventId"), Is.EqualTo(42L));
            Assert.That(entry.GetProperty("EventType"), Is.EqualTo("Arm"));
            Assert.That(entry.GetProperty("Partition"), Is.EqualTo(2));
            Assert.That(entry.GetProperty("SourceType"), Is.EqualTo("TouchMemory"));
            Assert.That(entry.GetProperty("SourceDescription"), Is.EqualTo("Ключ TouchMemory"));
            Assert.That(entry.GetProperty("SourceKey"), Is.EqualTo("0102"));
            Assert.That(entry.GetProperty("SourceKeyName"), Is.EqualTo("Vasya"));
            Assert.That(entry.HasProperty("SourcePhone"), Is.False);
            Assert.That(entry.HasProperty("UserName"), Is.False);
            Assert.That(entry.HasProperty("EventNumber"), Is.False);
            Assert.That(entry.HasProperty("Partitions"), Is.False);
            Assert.That(entry.HasProperty("ErrorCode"), Is.False);
        }

        [Test]
        public void LogEvents_ArmWithRemoteSource_LogsUserNameFromSource()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 50,
                Type = "Disarm",
                Partition = 2,
                Source = new ArmSource
                {
                    Type = "uGuardNet",
                    UserName = "operator"
                }
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("SourceType"), Is.EqualTo("uGuardNet"));
            Assert.That(entry.GetProperty("SourceDescription"), Is.EqualTo("uGuard по сети"));
            Assert.That(entry.GetProperty("UserName"), Is.EqualTo("operator"));
            Assert.That(entry.HasProperty("SourceKey"), Is.False);
            Assert.That(entry.HasProperty("SourceKeyName"), Is.False);
            Assert.That(entry.HasProperty("SourcePhone"), Is.False);
        }

        [Test]
        public void LogEvents_InputActive_LogsNumberAndPartitionsOnly()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 25,
                Type = "InputActive",
                Number = 16,
                Partitions = new[] { 1, 2, 3, 4 }
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventNumber"), Is.EqualTo(16));
            Assert.That(entry.GetProperty("Partitions"), Is.EqualTo(new[] { 1, 2, 3, 4 }));
            Assert.That(entry.HasProperty("Partition"), Is.False);
            Assert.That(entry.HasProperty("SourceType"), Is.False);
            Assert.That(entry.HasProperty("ErrorCode"), Is.False);
            Assert.That(entry.HasProperty("UserName"), Is.False);
        }

        [Test]
        public void LogEvents_InfoEvent_LogsOnlyEventIdAndType()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 28214,
                Type = "Info"
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.Message, Is.EqualTo("CCU event 28214 received: Info"));
            Assert.That(entry.GetProperty("EventId"), Is.EqualTo(28214L));
            Assert.That(entry.GetProperty("EventType"), Is.EqualTo("Info"));
            Assert.That(entry.HasProperty("EventNumber"), Is.False);
            Assert.That(entry.HasProperty("Partition"), Is.False);
            Assert.That(entry.HasProperty("Partitions"), Is.False);
            Assert.That(entry.HasProperty("SourceType"), Is.False);
            Assert.That(entry.HasProperty("SourceDescription"), Is.False);
            Assert.That(entry.HasProperty("SourceKey"), Is.False);
            Assert.That(entry.HasProperty("SourceKeyName"), Is.False);
            Assert.That(entry.HasProperty("SourcePhone"), Is.False);
            Assert.That(entry.HasProperty("UserName"), Is.False);
            Assert.That(entry.HasProperty("ErrorCode"), Is.False);
            Assert.That(entry.HasProperty("ErrorDescription"), Is.False);
        }

        [Test]
        public void LogEvents_ProfileApplied_LogsProfileNumber()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 37,
                Type = "ProfileApplied",
                Number = 1
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventNumber"), Is.EqualTo(1));
            Assert.That(entry.HasProperty("Partition"), Is.False);
            Assert.That(entry.HasProperty("Partitions"), Is.False);
            Assert.That(entry.HasProperty("SourceType"), Is.False);
            Assert.That(entry.HasProperty("ErrorCode"), Is.False);
        }

        [Test]
        public void LogEvents_ExtRuntimeError_LogsErrorCodeAndDescription()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 53,
                Type = "ExtRuntimeError",
                ErrorCode = 11
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("ErrorCode"), Is.EqualTo(11));
            Assert.That(entry.GetProperty("ErrorDescription"), Is.EqualTo("Превышено максимально допустимое время обработки события."));
            Assert.That(entry.HasProperty("EventNumber"), Is.False);
            Assert.That(entry.HasProperty("Partition"), Is.False);
            Assert.That(entry.HasProperty("SourceType"), Is.False);
        }

        [Test]
        public void LogEvents_UnknownEventType_LogsAllNonNullFields()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 54,
                Type = "FutureEvent",
                Number = 5,
                Partitions = new[] { 1, 2 },
                Partition = 3,
                Source = new ArmSource
                {
                    Type = "Shell",
                    UserName = "root"
                },
                ErrorCode = 3
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventNumber"), Is.EqualTo(5));
            Assert.That(entry.GetProperty("Partitions"), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(entry.GetProperty("Partition"), Is.EqualTo(3));
            Assert.That(entry.GetProperty("SourceType"), Is.EqualTo("Shell"));
            Assert.That(entry.GetProperty("SourceDescription"), Is.EqualTo("CCU shell"));
            Assert.That(entry.GetProperty("UserName"), Is.EqualTo("root"));
            Assert.That(entry.GetProperty("ErrorCode"), Is.EqualTo(3));
            Assert.That(entry.GetProperty("ErrorDescription"), Is.EqualTo("Деление на ноль."));
        }

        [Test]
        public void LogEvents_KnownEventTypeWithUnexpectedField_LogsUnexpectedField()
        {
            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);
            var @event = new Event
            {
                Id = 55,
                Type = "Info",
                Number = 7,
                Source = new ArmSource
                {
                    Type = "Button"
                }
            };

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventNumber"), Is.EqualTo(7));
            Assert.That(entry.GetProperty("SourceType"), Is.EqualTo("Button"));
            Assert.That(entry.GetProperty("SourceDescription"), Is.EqualTo("Кнопка"));
            Assert.That(entry.HasProperty("Partition"), Is.False);
            Assert.That(entry.HasProperty("ErrorCode"), Is.False);
        }

        [Test]
        public void Event_DeserializesUserNameFromSource()
        {
            var @event = JsonConvert.DeserializeObject<Event>(
                "{\"ID\":50,\"Type\":\"Disarm\",\"Partition\":2,\"Source\":{\"Type\":\"uGuardNet\",\"UserName\":\"Name\"}}");

            Assert.That(@event, Is.Not.Null);
            Assert.That(@event.Id, Is.EqualTo(50));
            Assert.That(@event.Type, Is.EqualTo("Disarm"));
            Assert.That(@event.Source, Is.Not.Null);
            Assert.That(@event.Source.Type, Is.EqualTo("uGuardNet"));
            Assert.That(@event.Source.UserName, Is.EqualTo("Name"));
        }

        [Test]
        public void LogEvents_UnknownJsonField_IsPreservedAndLogged()
        {
            var @event = JsonConvert.DeserializeObject<Event>(
                "{\"ID\":51,\"Type\":\"Info\",\"CustomField\":\"value\"}");

            Assert.That(@event, Is.Not.Null);
            Assert.That(@event.AdditionalData, Is.Not.Null);
            Assert.That(@event.AdditionalData["CustomField"].ToString(), Is.EqualTo("value"));

            var logger = new TestLogger<CcuEventLogger>();
            var eventLogger = new CcuEventLogger(logger);

            eventLogger.LogEvents(new[] { @event });

            Assert.That(logger.Entries, Has.Count.EqualTo(1));
            var entry = logger.Entries[0];
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.GetProperty("EventId"), Is.EqualTo(51L));
            Assert.That(entry.HasProperty("AdditionalData"), Is.True);

            var additionalData = (IDictionary<string, JToken>)entry.GetProperty("AdditionalData");
            Assert.That(additionalData["CustomField"].ToString(), Is.EqualTo("value"));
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
