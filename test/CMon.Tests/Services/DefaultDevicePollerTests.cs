using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CMon.Models.Ccu;
using CMon.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Prometheus.Client;
using Prometheus.Client.Collectors;

namespace CMon.Tests.Services
{
    public class DefaultDevicePollerTests
    {
        [Test]
        public async Task Poll_WhenAllRequestsSucceed_ReturnsSuccessAndKeepsExistingMetrics()
        {
            var calls = new List<string>();
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ProfilesInitial"))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ControlPoll"))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StateAndEvents"))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(calls, Is.EqualTo(new[] { "ProfilesInitial", "ControlPoll", "StateAndEvents" }));
            Assert.That(result.Requests, Has.Count.EqualTo(3));
            Assert.That(result.Requests, Has.All.Matches<PollRequestResult>(x => x.Success));
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));
            Assert.That(context.EventLogger.Entries[0].GetProperty("EventId"), Is.EqualTo(24L));

            var (samples, types) = await MetricsTestHelper.CollectAsync(context.Registry);

            AssertExistingMetric(samples, types, "ccu_modem_status", 5);
            AssertExistingMetric(samples, types, "ccu_signal_dbm", -70);
            AssertExistingMetric(samples, types, "ccu_signal_percent", 60);
            AssertExistingMetric(samples, types, "ccu_signal_strength", 4);
            AssertExistingMetric(samples, types, "ccu_power_active", 1);
            AssertExistingMetric(samples, types, "ccu_power_voltage", 12.3);
            AssertExistingMetric(samples, types, "ccu_balance", 100.5);
            AssertExistingMetric(samples, types, "ccu_temp", 25);
            AssertExistingMetric(samples, types, "ccu_case", 1);
            AssertExistingMetric(samples, types, "ccu_battery_charge", 90);
            AssertExistingMetric(samples, types, "ccu_battery_state", 0);
            AssertExistingMetric(samples, types, "ccu_in1_active", 1);
            AssertExistingMetric(samples, types, "ccu_in1_discrete", 2048);
            AssertExistingMetric(samples, types, "ccu_in1_voltage", 2048 * 10d / 4095);
            Assert.That(samples.FindByMetric("ccu_in1_temp"), Is.Not.Null);
            AssertExistingMetric(samples, types, "ccu_out1_active", 1);
        }

        [Test]
        public async Task Poll_WhenControlPollFails_SkipsStateAndEvents()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("timeout"));
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests, Has.Count.EqualTo(2));
            Assert.That(result.Requests[0].Endpoint, Is.EqualTo(CcuEndpoint.ProfilesInitial));
            Assert.That(result.Requests[0].Success, Is.True);
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.ControlPoll));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Timeout));
            Assert.That(context.PollerLogger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            gateway.Verify(
                x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenControlPollFailsWithCachedProfiles_ReturnsFailed()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);
            await context.Poller.Poll(CancellationToken.None);

            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("timeout"));

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
            Assert.That(result.Requests, Has.Count.EqualTo(1));
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.ControlPoll));
            gateway.Verify(
                x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public async Task Poll_WhenControlPollReturnsErrorStatus_SkipsStateAndEvents()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ControlPollResult
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    Status = new Status { Code = StatusCode.InsufficientRights, Description = "insufficient rights" }
                });
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.ControlPoll));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.StatusCode));
            Assert.That(result.FailedRequest.CcuStatusCode, Is.EqualTo(StatusCode.InsufficientRights));
            gateway.Verify(
                x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenStateAndEventsFails_ReturnsPartialAndAppliesControlPollData()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("connection reset"));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests, Has.Count.EqualTo(3));
            Assert.That(result.Requests[1].Success, Is.True);
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.StateAndEvents));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Network));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_signal_dbm")?.Value, Is.EqualTo(-70));
            Assert.That(samples.FindByMetric("ccu_temp"), Is.Null);
        }

        [Test]
        public async Task Poll_WhenStateProcessingFails_ReturnsPartialAndKeepsControlSuccess()
        {
            var state = CreateStateAndEvents();
            state.Battery = null;

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(state);

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests[1].Success, Is.True);
            Assert.That(result.Requests[2].Success, Is.False);
            Assert.That(result.Requests[2].FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.Requests[2].Exception, Is.InstanceOf<NullReferenceException>());

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_signal_dbm")?.Value, Is.EqualTo(-70));
        }

        [Test]
        public async Task Poll_WhenControlProcessingFails_ReturnsPartialAndSkipsStateAndEvents()
        {
            var control = CreateControlPoll();
            control.ControlPoll = null;

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(control);
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests[1].Success, Is.False);
            Assert.That(result.Requests[1].ApiResponseSuccess, Is.True);
            Assert.That(result.Requests[1].FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.Requests[1].Exception, Is.InstanceOf<NullReferenceException>());
            gateway.Verify(
                x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WithCachedProfilesAndRepeatedControlProcessingErrors_KeepsApiResponseSuccess()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);
            await context.Poller.Poll(CancellationToken.None);

            var invalidControl = CreateControlPoll();
            invalidControl.ControlPoll = null;
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(invalidControl);

            for (var i = 0; i < 3; i++)
            {
                var result = await context.Poller.Poll(CancellationToken.None);

                Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
                Assert.That(result.Requests, Has.Count.EqualTo(1));
                Assert.That(result.Requests[0].Success, Is.False);
                Assert.That(result.Requests[0].ApiResponseSuccess, Is.True);
                Assert.That(result.HasSuccessfulResponse, Is.True);
                Assert.That(result.Requests[0].FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            }
        }

        [Test]
        public async Task Poll_WhenUnexpectedExceptionOccurs_ReturnsFailureWithoutHidingException()
        {
            var exception = new InvalidOperationException("unexpected bug");
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.FailedRequest.Exception, Is.SameAs(exception));
        }

        [Test]
        public async Task Poll_WhenCancellationRequested_PropagatesCancellationAndDoesNotReturnFailure()
        {
            var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cancellation.Token));

            var context = CreateContext(gateway.Object);

            Assert.That(
                async () => await context.Poller.Poll(cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task Poll_SecondCall_UsesCachedProfilesInitial()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());

            var context = CreateContext(gateway.Object);

            await context.Poller.Poll(CancellationToken.None);
            var second = await context.Poller.Poll(CancellationToken.None);

            Assert.That(second.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(second.Requests, Has.Count.EqualTo(2));
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        private static void AssertExistingMetric(
            IReadOnlyList<CapturedSample> samples,
            IReadOnlyDictionary<string, MetricType> types,
            string name,
            double expectedValue)
        {
            Assert.That(samples.FindByMetric(name), Is.Not.Null, $"Metric {name} is missing.");
            Assert.That(samples.FindByMetric(name).Value, Is.EqualTo(expectedValue).Within(0.0001));
            Assert.That(types.ContainsKey(name), Is.True, $"Metric type for {name} is missing.");
        }

        private static DefaultDevicePollerContext CreateContext(ICcuGateway gateway)
        {
            var registry = new CollectorRegistry();
            var metricFactory = new MetricFactory(registry);
            var eventLogger = new TestLogger<CcuEventLogger>();
            var pollerLogger = new TestLogger<DefaultDevicePoller>();
            var settings = Options.Create(new AppOptions
            {
                Imei = "123456789012345",
                Username = "admin",
                Password = "secret",
                CacheMinutes = 60
            });

            var poller = new DefaultDevicePoller(
                pollerLogger,
                settings,
                new MemoryCache(new MemoryCacheOptions()),
                gateway,
                metricFactory,
                new CcuEventLogger(eventLogger));

            return new DefaultDevicePollerContext(poller, registry, eventLogger, pollerLogger);
        }

        private static ProfilesInitialResult CreateProfilesInitial()
        {
            return new ProfilesInitialResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                InputsSchema = new[] { "Input 1" },
                OutputsSchema = new[] { "Output 1" },
                ProfilesInitial = new ProfilesInitial
                {
                    Inputs = new[] { new ProfileInput { InputType = InputType.Rtd03 } }
                }
            };
        }

        private static ControlPollResult CreateControlPoll()
        {
            return new ControlPollResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                ControlPoll = new ControlPoll
                {
                    ModemStatus = 5,
                    Signal = new ControlPollSignal { dBm = -70, Percent = 60, Strength = 4 },
                    Balance = 0,
                    In = Array.Empty<float[]>(),
                    Out = Array.Empty<int>()
                }
            };
        }

        private static StateAndEventsResult CreateStateAndEvents()
        {
            return new StateAndEventsResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                Inputs = new[] { new Input { Active = 1, Voltage = 2048 } },
                Outputs = new[] { 1 },
                Partitions = new[] { "Arm" },
                Battery = new Battery { State = BatteryState.OK, Charge = 90 },
                Case = 1,
                Power = "12.3",
                Temp = 25,
                Balance = "100.5",
                Events = new[]
                {
                    new Event { Id = 24, Type = "InputPassive", Number = 1 }
                }
            };
        }

        private sealed class DefaultDevicePollerContext
        {
            public DefaultDevicePollerContext(
                DefaultDevicePoller poller,
                CollectorRegistry registry,
                TestLogger<CcuEventLogger> eventLogger,
                TestLogger<DefaultDevicePoller> pollerLogger)
            {
                Poller = poller;
                Registry = registry;
                EventLogger = eventLogger;
                PollerLogger = pollerLogger;
            }

            public DefaultDevicePoller Poller { get; }

            public CollectorRegistry Registry { get; }

            public TestLogger<CcuEventLogger> EventLogger { get; }

            public TestLogger<DefaultDevicePoller> PollerLogger { get; }
        }
    }
}
