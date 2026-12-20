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
        public async Task Poll_WhenAllRequestsSucceed_RunsInOrderAndPublishesStateBeforeControlCompletes()
        {
            var calls = new List<string>();
            var context = (DefaultDevicePollerContext)null;
            var eventsBeforeControl = 0;
            var tempBeforeControl = false;
            var inputActiveBeforeControl = false;

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StateAndEvents"))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    calls.Add("ControlPoll");
                    eventsBeforeControl = context.EventLogger.Entries.Count;
                    var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
                    tempBeforeControl = samples.FindByMetric("ccu_temp") != null;
                    inputActiveBeforeControl = samples.FindByMetric("ccu_in1_active") != null;
                    return CreateControlPoll();
                });
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ProfilesInitial"))
                .ReturnsAsync(CreateProfilesInitial(InputType.Rtd03));

            context = CreateContext(gateway.Object);

            var first = await context.Poller.Poll(CancellationToken.None);

            Assert.That(first.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(calls, Is.EqualTo(new[] { "StateAndEvents", "ControlPoll", "ProfilesInitial" }));
            Assert.That(first.Requests.Select(x => x.Endpoint), Is.EqualTo(new[] { CcuEndpoint.StateAndEvents, CcuEndpoint.ControlPoll }));
            Assert.That(first.Requests, Has.All.Matches<PollRequestResult>(x => x.Success));
            Assert.That(first.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(first.AuxiliaryRequests[0].Endpoint, Is.EqualTo(CcuEndpoint.ProfilesInitial));
            Assert.That(first.AuxiliaryRequests[0].Success, Is.True);
            Assert.That(context.Cache.TryGetValue(DefaultDevicePoller.ProfilesInitialCacheKey, out _), Is.True);
            Assert.That(context.Cache.TryGetValue(DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey, out _), Is.True);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));
            Assert.That(eventsBeforeControl, Is.EqualTo(1));
            Assert.That(tempBeforeControl, Is.True);
            Assert.That(inputActiveBeforeControl, Is.True);

            calls.Clear();
            context.EventLogger.Entries.Clear();

            var second = await context.Poller.Poll(CancellationToken.None);

            Assert.That(second.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(calls, Is.EqualTo(new[] { "StateAndEvents", "ControlPoll" }));
            Assert.That(second.AuxiliaryRequests, Is.Empty);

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
        public async Task Poll_WhenStateAndEventsFails_SkipsControlPollAndProfilesInitial()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("timeout"));
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial(InputType.Rtd03));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
            Assert.That(result.Requests, Has.Count.EqualTo(1));
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.StateAndEvents));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Timeout));
            Assert.That(result.AuxiliaryRequests, Is.Empty);
            Assert.That(context.PollerLogger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            gateway.Verify(
                x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenStateAndEventsReturnsErrorStatus_SkipsAuxiliaryRequests()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StateAndEventsResult
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    Status = new Status { Code = StatusCode.InsufficientRights, Description = "insufficient rights" }
                });

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.StateAndEvents));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.StatusCode));
            Assert.That(result.FailedRequest.CcuStatusCode, Is.EqualTo(StatusCode.InsufficientRights));
            gateway.Verify(
                x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenControlPollFails_StillAttemptsProfilesInitialAndReturnsPartial()
        {
            var calls = new List<string>();
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StateAndEvents"))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ControlPoll"))
                .ThrowsAsync(new HttpRequestException("connection reset"));
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ProfilesInitial"))
                .ReturnsAsync(CreateProfilesInitial(InputType.Rtd03));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(calls, Is.EqualTo(new[] { "StateAndEvents", "ControlPoll", "ProfilesInitial" }));
            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests, Has.Count.EqualTo(2));
            Assert.That(result.Requests[0].Success, Is.True);
            Assert.That(result.FailedRequest.Endpoint, Is.EqualTo(CcuEndpoint.ControlPoll));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Network));
            Assert.That(result.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(result.AuxiliaryRequests[0].Success, Is.True);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_temp")?.Value, Is.EqualTo(25));
            Assert.That(samples.FindByMetric("ccu_signal_dbm"), Is.Null);
        }

        [Test]
        public async Task Poll_WhenControlPollProcessingFails_KeepsStateDataAndStillUpdatesProfile()
        {
            var control = CreateControlPoll();
            control.ControlPoll = null;

            var calls = new List<string>();
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StateAndEvents"))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ControlPoll"))
                .ReturnsAsync(control);
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("ProfilesInitial"))
                .ReturnsAsync(CreateProfilesInitial(InputType.Rtd03));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(calls, Is.EqualTo(new[] { "StateAndEvents", "ControlPoll", "ProfilesInitial" }));
            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Partial));
            Assert.That(result.Requests[0].Success, Is.True);
            Assert.That(result.Requests[1].Success, Is.False);
            Assert.That(result.Requests[1].FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.Requests[1].Exception, Is.InstanceOf<NullReferenceException>());
            Assert.That(result.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(result.AuxiliaryRequests[0].Success, Is.True);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_temp")?.Value, Is.EqualTo(25));
            Assert.That(samples.FindByMetric("ccu_signal_dbm"), Is.Null);
        }

        [Test]
        public async Task Poll_WhenProfilesInitialFails_ReturnsSuccessAndSkipsUnknownInputTemperature()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("timeout"));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(result.Requests, Has.Count.EqualTo(2));
            Assert.That(result.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(result.AuxiliaryRequests[0].Success, Is.False);
            Assert.That(result.AuxiliaryRequests[0].FailureReason, Is.EqualTo(PollFailureReason.Timeout));
            Assert.That(context.Cache.TryGetValue(DefaultDevicePoller.ProfilesInitialCacheKey, out _), Is.False);
            Assert.That(context.Cache.TryGetValue(DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey, out _), Is.True);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_temp")?.Value, Is.EqualTo(25));
            Assert.That(samples.FindByMetric("ccu_in1_active")?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_in1_discrete")?.Value, Is.EqualTo(2048));
            Assert.That(samples.FindByMetric("ccu_in1_voltage"), Is.Not.Null);
            Assert.That(samples.FindByMetric("ccu_in1_temp"), Is.Null);

            await context.Poller.Poll(CancellationToken.None);

            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public async Task Poll_WithCachedProfile_WhenRefreshFails_UsesLastSuccessfulProfile()
        {
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateProfilesInitial(InputType.Rtd02));

            var context = CreateContext(gateway.Object);
            await context.Poller.Poll(CancellationToken.None);

            Assert.That(context.Cache.Get<ProfilesInitialResult>(DefaultDevicePoller.ProfilesInitialCacheKey), Is.Not.Null);

            context.Cache.Remove(DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey);
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("refresh timeout"));

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(result.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(result.AuxiliaryRequests[0].Success, Is.False);
            Assert.That(context.Cache.Get<ProfilesInitialResult>(DefaultDevicePoller.ProfilesInitialCacheKey), Is.Not.Null);
            Assert.That(context.Cache.TryGetValue(DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey, out _), Is.True);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_in1_temp"), Is.Not.Null);

            await context.Poller.Poll(CancellationToken.None);

            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        [Test]
        public async Task Poll_ProfileRefresh_UsesCacheMinutesIntervalAndUpdatesTemperature()
        {
            var clock = new TestClock { UtcNow = DateTimeOffset.FromUnixTimeSeconds(1700000000) };
            var profileCallCount = 0;
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    profileCallCount++;
                    return CreateProfilesInitial(profileCallCount == 1 ? InputType.Rtd02 : InputType.Rtd03);
                });

            var context = CreateContext(gateway.Object, clock);

            await context.Poller.Poll(CancellationToken.None);
            Assert.That(profileCallCount, Is.EqualTo(1));

            clock.UtcNow = clock.UtcNow.AddMinutes(59);
            await context.Poller.Poll(CancellationToken.None);
            Assert.That(profileCallCount, Is.EqualTo(1));

            var (samplesBeforeRefresh, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samplesBeforeRefresh.FindByMetric("ccu_in1_temp")?.Value,
                Is.EqualTo(ExpectedRtd02(2048)).Within(0.0001));

            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            await context.Poller.Poll(CancellationToken.None);
            Assert.That(profileCallCount, Is.EqualTo(2));

            await context.Poller.Poll(CancellationToken.None);

            var (samplesAfterRefresh, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samplesAfterRefresh.FindByMetric("ccu_in1_temp")?.Value,
                Is.EqualTo(ExpectedRtd03(2048)).Within(0.0001));
        }

        [Test]
        public async Task Poll_ProfileRetry_UsesProfileRetrySecondsInterval()
        {
            var clock = new TestClock { UtcNow = DateTimeOffset.FromUnixTimeSeconds(1700000000) };
            var profileCallCount = 0;
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    profileCallCount++;
                    if (profileCallCount == 1)
                    {
                        throw new TaskCanceledException("profile timeout");
                    }

                    return CreateProfilesInitial(InputType.Rtd03);
                });

            var context = CreateContext(gateway.Object, clock);

            var first = await context.Poller.Poll(CancellationToken.None);
            Assert.That(first.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(profileCallCount, Is.EqualTo(1));

            clock.UtcNow = clock.UtcNow.AddSeconds(119);
            await context.Poller.Poll(CancellationToken.None);
            Assert.That(profileCallCount, Is.EqualTo(1));

            clock.UtcNow = clock.UtcNow.AddSeconds(2);
            var retried = await context.Poller.Poll(CancellationToken.None);
            Assert.That(retried.Outcome, Is.EqualTo(PollOutcome.Success));
            Assert.That(retried.AuxiliaryRequests, Has.Count.EqualTo(1));
            Assert.That(retried.AuxiliaryRequests[0].Success, Is.True);
            Assert.That(profileCallCount, Is.EqualTo(2));
            Assert.That(context.Cache.Get<ProfilesInitialResult>(DefaultDevicePoller.ProfilesInitialCacheKey), Is.Not.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Poll_WhenProfileChangesFromRtd03ToUnknownOrDiscrete_RemovesTemperatureSeries(bool incompleteProfile)
        {
            var clock = new TestClock { UtcNow = DateTimeOffset.FromUnixTimeSeconds(1700000000) };
            var profileCallCount = 0;
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    profileCallCount++;
                    if (profileCallCount == 1)
                    {
                        return CreateProfilesInitial(InputType.Rtd03);
                    }

                    if (incompleteProfile)
                    {
                        return new ProfilesInitialResult
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            Status = new Status { Code = StatusCode.Ok },
                            InputsSchema = new[] { "Input 1" },
                            OutputsSchema = new[] { "Output 1" },
                            ProfilesInitial = new ProfilesInitial
                            {
                                Inputs = Array.Empty<ProfileInput>()
                            }
                        };
                    }

                    return CreateProfilesInitial(InputType.Discrete);
                });

            var context = CreateContext(gateway.Object, clock);

            await context.Poller.Poll(CancellationToken.None);
            clock.UtcNow = clock.UtcNow.AddMinutes(61);
            await context.Poller.Poll(CancellationToken.None);

            var (samplesWithTemp, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samplesWithTemp.FindByMetric("ccu_in1_temp"), Is.Not.Null);

            await context.Poller.Poll(CancellationToken.None);

            var (samplesWithoutTemp, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samplesWithoutTemp.FindByMetric("ccu_in1_temp"), Is.Null);
            Assert.That(samplesWithoutTemp.FindByMetric("ccu_in1_active"), Is.Not.Null);
            Assert.That(samplesWithoutTemp.FindByMetric("ccu_in1_voltage"), Is.Not.Null);
        }

        [Test]
        public async Task Poll_WithIncompleteProfile_PublishesKnownTemperaturesAndSkipsUnknown()
        {
            var state = CreateStateAndEvents(
                inputs: new[]
                {
                    new Input { Active = 1, Voltage = 2048 },
                    new Input { Active = 1, Voltage = 1024 }
                });
            var profile = new ProfilesInitialResult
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

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(state);
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());

            var context = CreateContext(gateway.Object);
            context.Cache.Set(DefaultDevicePoller.ProfilesInitialCacheKey, profile);
            context.Cache.Set(
                DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey,
                true,
                TimeSpan.FromMinutes(60));

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Success));
            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_in1_temp"), Is.Not.Null);
            Assert.That(samples.FindByMetric("ccu_in2_temp"), Is.Null);
            Assert.That(samples.FindByMetric("ccu_in2_active")?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_in2_voltage"), Is.Not.Null);
        }

        [Test]
        public async Task Poll_WhenProfileHasInputTypes_ComputesTemperaturesWithoutRtd03Fallback()
        {
            var state = CreateStateAndEvents(
                inputs: new[]
                {
                    new Input { Active = 1, Voltage = 1000 },
                    new Input { Active = 1, Voltage = 2000 },
                    new Input { Active = 1, Voltage = 1500 }
                });
            var profile = new ProfilesInitialResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                InputsSchema = new[] { "In1", "In2", "In3" },
                OutputsSchema = new[] { "Out1" },
                ProfilesInitial = new ProfilesInitial
                {
                    Inputs = new[]
                    {
                        new ProfileInput { InputType = InputType.Rtd02 },
                        new ProfileInput { InputType = InputType.Rtd03 },
                        new ProfileInput { InputType = InputType.Rtd04 }
                    }
                }
            };

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(state);
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());

            var context = CreateContext(gateway.Object);
            context.Cache.Set(DefaultDevicePoller.ProfilesInitialCacheKey, profile);
            context.Cache.Set(
                DefaultDevicePoller.ProfilesInitialNextAttemptCacheKey,
                true,
                TimeSpan.FromMinutes(60));

            await context.Poller.Poll(CancellationToken.None);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);

            Assert.That(samples.FindByMetric("ccu_in1_temp")?.Value, Is.EqualTo(ExpectedRtd02(1000)).Within(0.0001));
            Assert.That(samples.FindByMetric("ccu_in2_temp")?.Value, Is.EqualTo(ExpectedRtd03(2000)).Within(0.0001));
            Assert.That(samples.FindByMetric("ccu_in3_temp")?.Value, Is.EqualTo(ExpectedRtd04(1500)).Within(0.0001));
        }

        [Test]
        public async Task Poll_WhenStateProcessingFails_ReturnsFailedAndSkipsAuxiliaryRequests()
        {
            var state = CreateStateAndEvents();
            state.Battery = null;

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(state);

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
            Assert.That(result.Requests, Has.Count.EqualTo(1));
            Assert.That(result.Requests[0].Success, Is.False);
            Assert.That(result.Requests[0].FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.Requests[0].Exception, Is.InstanceOf<NullReferenceException>());
            Assert.That(result.AuxiliaryRequests, Is.Empty);
            gateway.Verify(
                x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenStateRequestThrowsUnexpected_ReturnsFailureWithoutHidingException()
        {
            var exception = new InvalidOperationException("unexpected bug");
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(CancellationToken.None);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Failed));
            Assert.That(result.FailedRequest.FailureReason, Is.EqualTo(PollFailureReason.Unexpected));
            Assert.That(result.FailedRequest.Exception, Is.SameAs(exception));
        }

        [Test]
        public async Task Poll_WhenCancellationRequestedDuringStateRequest_ReturnsCancelledWithoutFailure()
        {
            var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cancellation.Token));

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(cancellation.Token);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Cancelled));
            Assert.That(result.Requests, Is.Empty);
            Assert.That(result.AuxiliaryRequests, Is.Empty);
            gateway.Verify(
                x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task Poll_WhenCancelledDuringControlPoll_PreservesCompletedStateRequest()
        {
            var cancellation = new CancellationTokenSource();
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Returns((Auth _, CancellationToken token) =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(token);
                });

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(cancellation.Token);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Cancelled));
            Assert.That(result.Requests, Has.Count.EqualTo(1));
            Assert.That(result.Requests[0].Endpoint, Is.EqualTo(CcuEndpoint.StateAndEvents));
            Assert.That(result.Requests[0].Success, Is.True);
            Assert.That(result.AuxiliaryRequests, Is.Empty);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));
            gateway.Verify(
                x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()),
                Times.Never);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_temp")?.Value, Is.EqualTo(25));
        }

        [Test]
        public async Task Poll_WhenCancelledDuringProfilesInitial_PreservesCompletedMainRequests()
        {
            var cancellation = new CancellationTokenSource();
            var gateway = new Mock<ICcuGateway>();
            gateway.Setup(x => x.GetStateAndEvents(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateStateAndEvents());
            gateway.Setup(x => x.GetControlPoll(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateControlPoll());
            gateway.Setup(x => x.GetProfilesInitial(It.IsAny<Auth>(), It.IsAny<CancellationToken>()))
                .Returns((Auth _, CancellationToken token) =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(token);
                });

            var context = CreateContext(gateway.Object);

            var result = await context.Poller.Poll(cancellation.Token);

            Assert.That(result.Outcome, Is.EqualTo(PollOutcome.Cancelled));
            Assert.That(result.Requests, Has.Count.EqualTo(2));
            Assert.That(result.Requests, Has.All.Matches<PollRequestResult>(x => x.Success));
            Assert.That(result.AuxiliaryRequests, Is.Empty);
            Assert.That(context.EventLogger.Entries, Has.Count.EqualTo(1));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_signal_dbm")?.Value, Is.EqualTo(-70));
        }

        private static double ExpectedRtd02(long discrete)
        {
            var voltage = discrete * 10d / 4095;
            return (voltage / 3d - 0.5d) / 0.01d;
        }

        private static double ExpectedRtd03(long discrete)
        {
            var voltage = discrete * 10d / 4095;
            return (voltage / 5d - 0.5d) / 0.01d;
        }

        private static double ExpectedRtd04(long discrete)
        {
            var voltage = discrete * 10d / 4095;
            return -3.03641d * Math.Pow(voltage, 3)
                + 25.5916d * Math.Pow(voltage, 2)
                - 87.9556d * voltage + 120.641d;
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

        private static DefaultDevicePollerContext CreateContext(
            ICcuGateway gateway,
            TestClock clock = null,
            Action<AppOptions> configure = null)
        {
            var registry = new CollectorRegistry();
            var metricFactory = new MetricFactory(registry);
            var eventLogger = new TestLogger<CcuEventLogger>();
            var pollerLogger = new TestLogger<DefaultDevicePoller>();
            clock ??= new TestClock();
            var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
            var options = new AppOptions
            {
                Imei = "123456789012345",
                Username = "admin",
                Password = "secret",
                CacheMinutes = 60,
                ProfileRetrySeconds = 120
            };
            configure?.Invoke(options);
            var settings = Options.Create(options);

            var poller = new DefaultDevicePoller(
                pollerLogger,
                settings,
                cache,
                gateway,
                metricFactory,
                new CcuEventLogger(eventLogger));

            return new DefaultDevicePollerContext(poller, registry, eventLogger, pollerLogger, cache, clock);
        }

        private static ProfilesInitialResult CreateProfilesInitial(InputType inputType)
        {
            return new ProfilesInitialResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                InputsSchema = new[] { "Input 1" },
                OutputsSchema = new[] { "Output 1" },
                ProfilesInitial = new ProfilesInitial
                {
                    Inputs = new[] { new ProfileInput { InputType = inputType } }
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

        private static StateAndEventsResult CreateStateAndEvents(
            Input[] inputs = null,
            Event[] events = null)
        {
            return new StateAndEventsResult
            {
                HttpStatusCode = HttpStatusCode.OK,
                Status = new Status { Code = StatusCode.Ok },
                Inputs = inputs ?? new[] { new Input { Active = 1, Voltage = 2048 } },
                Outputs = new[] { 1 },
                Partitions = new[] { "Arm" },
                Battery = new Battery { State = BatteryState.OK, Charge = 90 },
                Case = 1,
                Power = "12.3",
                Temp = 25,
                Balance = "100.5",
                Events = events ?? new[]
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
                TestLogger<DefaultDevicePoller> pollerLogger,
                IMemoryCache cache,
                TestClock clock)
            {
                Poller = poller;
                Registry = registry;
                EventLogger = eventLogger;
                PollerLogger = pollerLogger;
                Cache = cache;
                Clock = clock;
            }

            public DefaultDevicePoller Poller { get; }

            public CollectorRegistry Registry { get; }

            public TestLogger<CcuEventLogger> EventLogger { get; }

            public TestLogger<DefaultDevicePoller> PollerLogger { get; }

            public IMemoryCache Cache { get; }

            public TestClock Clock { get; }
        }
    }
}
