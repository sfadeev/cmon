using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CMon.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Prometheus.Client;
using Prometheus.Client.Collectors;

namespace CMon.Tests.Services
{
    public class PollingWorkerTests
    {
        [Test]
        public void AppOptions_HaveExpectedDefaults()
        {
            var options = new AppOptions();

            Assert.That(options.PollSeconds, Is.EqualTo(15));
            Assert.That(options.MaxPollIntervalSeconds, Is.EqualTo(60));
            Assert.That(options.HttpTimeoutSeconds, Is.EqualTo(30));
            Assert.That(options.ProfileRetrySeconds, Is.EqualTo(120));
            Assert.That(options.ConnectionLossWarningMinutes, Is.EqualTo(180));
        }

        [Test]
        public async Task ProcessPollResult_InitialSuccess_SetsOnlineWithoutRecoveryLog()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            var delay = context.Worker.ProcessPollResult(
                SuccessResult(),
                TimeSpan.FromSeconds(2),
                now);

            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(13)));
            var initialLog = context.Logger.Entries.Single(x => x.Level == LogLevel.Information);
            Assert.That(initialLog.Message, Is.EqualTo("CCU API initial poll succeeded, state is Online."));
            Assert.That(initialLog.GetProperty("State"), Is.EqualTo("Online"));
            Assert.That(
                context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning),
                Is.False);
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("availability restored")),
                Is.False);

            var (samples, types) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "online"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "degraded"))?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "unavailable"))?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total", ("result", "success"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_poll_interval_seconds")?.Value, Is.EqualTo(15));
            Assert.That(samples.FindByMetric("ccu_consecutive_failures")?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_last_full_success_timestamp_seconds")?.Value, Is.EqualTo(1700000000));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(1700000000));
            Assert.That(samples.FindByMetric("ccu_request_failures_total"), Is.Null);
            Assert.That(types.ContainsKey("ccu_last_poll_cycle_completed_timestamp_seconds"), Is.True);
        }

        [Test]
        public async Task ProcessPollResult_Failure_UpdatesFailureAndDurationMetrics()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            var delay = context.Worker.ProcessPollResult(
                FailureResult(PollFailureReason.Timeout, new TaskCanceledException("timeout")),
                TimeSpan.FromSeconds(31),
                now);

            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(1));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(30)));

            var (samples, types) = await MetricsTestHelper.CollectAsync(context.Registry);

            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "degraded"))?.Value, Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_poll_cycles_total", ("result", "failure"))?.Value,
                Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_request_failures_total", ("endpoint", "StateAndEvents"), ("reason", "timeout"))?.Value,
                Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_consecutive_failures")?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_poll_interval_seconds")?.Value, Is.EqualTo(30));
            Assert.That(types["ccu_connection_state"], Is.EqualTo(MetricType.Gauge));
            Assert.That(types["ccu_poll_cycles_total"], Is.EqualTo(MetricType.Counter));
            Assert.That(types["ccu_request_failures_total"], Is.EqualTo(MetricType.Counter));
            Assert.That(types["ccu_last_success_timestamp_seconds"], Is.EqualTo(MetricType.Gauge));
            Assert.That(types["ccu_last_full_success_timestamp_seconds"], Is.EqualTo(MetricType.Gauge));
            Assert.That(types["ccu_request_duration_seconds"], Is.EqualTo(MetricType.Histogram));
            Assert.That(types["ccu_consecutive_failures"], Is.EqualTo(MetricType.Gauge));
            Assert.That(types["ccu_poll_interval_seconds"], Is.EqualTo(MetricType.Gauge));
            Assert.That(types["ccu_last_poll_cycle_completed_timestamp_seconds"], Is.EqualTo(MetricType.Gauge));
            Assert.That(
                samples.Any(x => x.MetricName == "ccu_request_duration_seconds"),
                Is.True);
        }

        [Test]
        public void ProcessPollResult_BackoffStateTransitionsAndRecovery_WorkAsExpected()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), start);
            context.Logger.Entries.Clear();

            var failure = FailureResult(PollFailureReason.Timeout, new TaskCanceledException("timeout"));

            var delay1 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(31), start.AddSeconds(16));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(1));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(1));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay1, Is.EqualTo(TimeSpan.FromSeconds(30)));

            var transition1 = context.Logger.Entries.Single(x => x.Message.Contains("availability changed"));
            Assert.That(transition1.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(transition1.Message, Does.Contain("availability changed"));
            Assert.That(transition1.GetProperty("PreviousState"), Is.EqualTo("Online"));
            Assert.That(transition1.GetProperty("State"), Is.EqualTo("Degraded"));
            Assert.That(transition1.GetProperty("Endpoint"), Is.EqualTo("StateAndEvents"));
            Assert.That(transition1.GetProperty("FailureReason"), Is.EqualTo("Timeout"));
            Assert.That(transition1.GetProperty("ConsecutiveFailures"), Is.EqualTo(1));
            Assert.That(transition1.GetProperty("PollIntervalSeconds"), Is.EqualTo(30d));
            Assert.That(transition1.Exception, Is.TypeOf<TaskCanceledException>());
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            context.Logger.Entries.Clear();

            var delay2 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(50));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(2));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(delay2, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Debug), Is.True);

            context.Logger.Entries.Clear();

            var delay3 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(110));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Unavailable));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(delay3, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Information), Is.False);
            var unavailableTransition = context.Logger.Entries.Single(x => x.Message.Contains("availability changed"));
            Assert.That(unavailableTransition.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(unavailableTransition.GetProperty("State"), Is.EqualTo("Unavailable"));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            context.Logger.Entries.Clear();

            var delay4 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(230));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Unavailable));
            Assert.That(delay4, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Debug), Is.True);

            context.Logger.Entries.Clear();

            var partial = PartialResult();
            var delay5 = context.Worker.ProcessPollResult(partial, TimeSpan.FromSeconds(3), start.AddSeconds(351));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(5));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay5, Is.EqualTo(TimeSpan.FromSeconds(27)));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Information), Is.False);
            var partialTransition = context.Logger.Entries.Single(x => x.Message.Contains("availability changed"));
            Assert.That(partialTransition.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(
                partialTransition.GetProperty("PreviousState"),
                Is.EqualTo("Unavailable"));
            Assert.That(
                partialTransition.GetProperty("State"),
                Is.EqualTo("Degraded"));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            context.Logger.Entries.Clear();

            var recovery = SuccessResult();
            var delay6 = context.Worker.ProcessPollResult(recovery, TimeSpan.FromSeconds(5), start.AddSeconds(400));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(delay6, Is.EqualTo(TimeSpan.FromSeconds(10)));

            var recoveryLog = context.Logger.Entries.Single(x => x.Message.Contains("availability restored"));
            Assert.That(recoveryLog.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(recoveryLog.GetProperty("PreviousState"), Is.EqualTo("Degraded"));
            Assert.That(recoveryLog.GetProperty("State"), Is.EqualTo("Online"));
            Assert.That(recoveryLog.GetProperty("FailureDurationSeconds"), Is.EqualTo(384d));
            Assert.That(recoveryLog.GetProperty("FailedCycles"), Is.EqualTo(5));
            Assert.That(recoveryLog.GetProperty("LastEndpoint"), Is.EqualTo("ControlPoll"));
            Assert.That(recoveryLog.GetProperty("LastFailureReason"), Is.EqualTo("Timeout"));
        }

        [Test]
        public void ProcessPollResult_PartialRecovery_ReducesBackoffAndUsesStartToStartDelay()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), now);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(15));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(45));

            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(60)));

            var delay1 = context.Worker.ProcessPollResult(PartialResult(), TimeSpan.FromSeconds(5), now.AddSeconds(105));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay1, Is.EqualTo(TimeSpan.FromSeconds(25)));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));

            var delay2 = context.Worker.ProcessPollResult(PartialResult(), TimeSpan.FromSeconds(35), now.AddSeconds(135));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay2, Is.EqualTo(TimeSpan.Zero));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(4));

            var delay3 = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(170));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay3, Is.EqualTo(TimeSpan.FromSeconds(30)));
        }

        [Test]
        public void ProcessPollResult_ProcessingErrorWithSuccessfulApiResponse_DoesNotBecomeUnavailable()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), now);

            var result = PollResult.Failed(new[]
            {
                new PollRequestResult
                {
                    Endpoint = CcuEndpoint.StateAndEvents,
                    Success = false,
                    ApiResponseSuccess = true,
                    Duration = TimeSpan.FromSeconds(1),
                    FailureReason = PollFailureReason.Unexpected,
                    Exception = new NullReferenceException("processing bug")
                }
            });

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(15));
            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(45));
            var delay3 = context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(105));

            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(delay3, Is.EqualTo(TimeSpan.FromSeconds(60)));
        }

        [Test]
        public void ProcessPollResult_BackoffIsCappedAtConfiguredMaximum()
        {
            var context = CreateWorker(options => options.MaxPollIntervalSeconds = 45);
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), now);

            var delay1 = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(15));
            var delay2 = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(45));
            var delay3 = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(90));

            Assert.That(delay1, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(delay2, Is.EqualTo(TimeSpan.FromSeconds(45)));
            Assert.That(delay3, Is.EqualTo(TimeSpan.FromSeconds(45)));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(45)));
        }

        [Test]
        public void ProcessPollResult_InvalidConfigurationIsClampedToSafeIntervals()
        {
            var context = CreateWorker(options =>
            {
                options.PollSeconds = 15;
                options.MaxPollIntervalSeconds = 5;
            });
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            var delay = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now);

            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(15)));
        }

        [Test]
        public void ProcessPollResult_ExcessiveConfigurationIsClampedToSafeUpperBound()
        {
            var context = CreateWorker(options =>
            {
                options.PollSeconds = int.MaxValue;
                options.MaxPollIntervalSeconds = int.MaxValue;
            });
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            var delay = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now);

            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(86400)));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(86400)));
        }

        [Test]
        public void ProcessPollResult_SuccessUsesStartToStartDelay()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            var delay = context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(5), now);
            var immediateDelay = context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(20), now.AddSeconds(20));

            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(10)));
            Assert.That(immediateDelay, Is.EqualTo(TimeSpan.Zero));
        }

        [Test]
        public void ProcessPollResult_FailedCyclePauseIsCountedAfterCycleCompletion()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), now);
            var delay = context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(29), now.AddSeconds(15));

            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(30)));
        }

        [Test]
        public void ProcessPollResult_ExpectedRepeatedFailureIsDebug_UnexpectedFailureIsError()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.FromSeconds(1), now);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.FromSeconds(1), now.AddSeconds(15));
            context.Logger.Entries.Clear();

            var timeoutException = new TaskCanceledException("timeout");
            context.Worker.ProcessPollResult(
                FailureResult(PollFailureReason.Timeout, timeoutException),
                TimeSpan.FromSeconds(1),
                now.AddSeconds(45));

            Assert.That(context.Logger.Entries.Count(x => x.Level == LogLevel.Debug), Is.EqualTo(1));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Error), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            context.Logger.Entries.Clear();

            var unexpectedException = new InvalidOperationException("bug");
            context.Worker.ProcessPollResult(
                FailureResult(PollFailureReason.Unexpected, unexpectedException),
                TimeSpan.FromSeconds(1),
                now.AddSeconds(105));

            var error = context.Logger.Entries.Single(x => x.Level == LogLevel.Error);
            Assert.That(error.Exception, Is.SameAs(unexpectedException));
            Assert.That(error.GetProperty("FailureReason"), Is.EqualTo("Unexpected"));
        }

        [Test]
        public async Task ProcessPollResult_ProfileAuxiliaryLoggingAndMetricsDoNotAffectConnectionState()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
            var timeoutException = new TaskCanceledException("profile timeout");

            var result = SuccessResult(AuxiliaryRequest(
                CcuEndpoint.ProfilesInitial,
                success: false,
                reason: PollFailureReason.Timeout,
                exception: timeoutException));

            var delay = context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(2), now);

            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(13)));

            var firstProfileFailure = context.Logger.Entries.Single(x =>
                x.Level == LogLevel.Information
                && Equals(x.GetProperty("Endpoint"), CcuEndpoint.ProfilesInitial.ToString()));
            Assert.That(firstProfileFailure.GetProperty("FailureReason"), Is.EqualTo("Timeout"));
            Assert.That(firstProfileFailure.GetProperty("ConsecutiveFailures"), Is.EqualTo(1));
            Assert.That(firstProfileFailure.Exception, Is.SameAs(timeoutException));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "online"))?.Value, Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_request_failures_total", ("endpoint", "ProfilesInitial"), ("reason", "timeout"))?.Value,
                Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "ProfilesInitial")),
                Is.Null);
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(1700000000));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total", ("result", "partial"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total", ("result", "success")), Is.Null);
            Assert.That(
                samples.FindByMetric("ccu_last_full_success_timestamp_seconds")?.Value,
                Is.Not.EqualTo(1700000000d));

            context.Logger.Entries.Clear();

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(2), now.AddSeconds(15));

            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(context.Logger.Entries.Count(x => x.Level == LogLevel.Debug), Is.EqualTo(1));

            context.Logger.Entries.Clear();

            var recovered = SuccessResult(AuxiliaryRequest(CcuEndpoint.ProfilesInitial, success: true));
            context.Worker.ProcessPollResult(recovered, TimeSpan.FromSeconds(2), now.AddSeconds(30));

            var info = context.Logger.Entries.Single(x => x.Level == LogLevel.Information);
            Assert.That(info.Message, Does.Contain("profiles initialization recovered"));
            Assert.That(info.GetProperty("Endpoint"), Is.EqualTo("ProfilesInitial"));
            Assert.That(info.GetProperty("FailedAttempts"), Is.EqualTo(2));
            Assert.That(info.GetProperty("FailureDurationSeconds"), Is.EqualTo(30d));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));

            var (recoveredSamples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(recoveredSamples.FindByMetric("ccu_poll_cycles_total", ("result", "success"))?.Value, Is.EqualTo(1));
            Assert.That(
                recoveredSamples.FindByMetric("ccu_last_full_success_timestamp_seconds")?.Value,
                Is.EqualTo(1700000030d));
            Assert.That(
                recoveredSamples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "ProfilesInitial"))?.Value,
                Is.EqualTo(1700000030d));

            context.Logger.Entries.Clear();

            var unexpected = SuccessResult(AuxiliaryRequest(
                CcuEndpoint.ProfilesInitial,
                success: false,
                reason: PollFailureReason.Unexpected,
                exception: new InvalidOperationException("profile bug")));
            context.Worker.ProcessPollResult(unexpected, TimeSpan.FromSeconds(2), now.AddSeconds(45));

            var firstUnexpected = context.Logger.Entries.Single(x => x.Level == LogLevel.Error);
            Assert.That(firstUnexpected.GetProperty("Endpoint"), Is.EqualTo("ProfilesInitial"));
            Assert.That(firstUnexpected.GetProperty("FailureReason"), Is.EqualTo("Unexpected"));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));

            context.Logger.Entries.Clear();
            context.Worker.ProcessPollResult(unexpected, TimeSpan.FromSeconds(2), now.AddSeconds(60));

            Assert.That(context.Logger.Entries.Count(x => x.Level == LogLevel.Error), Is.EqualTo(1));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));

            var (afterUnexpected, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                afterUnexpected.FindByMetric("ccu_last_full_success_timestamp_seconds")?.Value,
                Is.EqualTo(1700000030d));
        }

        [Test]
        public async Task ProcessPollResult_SuccessTimestampUsesRequestCompletionTime()
        {
            var context = CreateWorker();
            var completedAt = DateTimeOffset.FromUnixTimeSeconds(1700000100);
            var cycleCompletedAt = DateTimeOffset.FromUnixTimeSeconds(1700000120);

            var stateRequest = Request(CcuEndpoint.StateAndEvents, true);
            stateRequest = new PollRequestResult
            {
                Endpoint = stateRequest.Endpoint,
                Success = stateRequest.Success,
                ApiResponseSuccess = stateRequest.ApiResponseSuccess,
                Duration = stateRequest.Duration,
                CompletedAt = completedAt,
                FailureReason = stateRequest.FailureReason,
                Exception = stateRequest.Exception,
                HttpStatusCode = stateRequest.HttpStatusCode,
                CcuStatusCode = stateRequest.CcuStatusCode
            };
            var result = PollResult.Success(new[]
            {
                stateRequest,
                Request(CcuEndpoint.ControlPoll, true)
            });

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(3), cycleCompletedAt);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(completedAt.ToUnixTimeSeconds()));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "ControlPoll"))?.Value,
                Is.EqualTo(cycleCompletedAt.ToUnixTimeSeconds()));
        }

        [Test]
        public async Task RunAsync_UsesFullBackoffDelayAfterFailedCycleAndTracksCompletedCycle()
        {
            var cancellation = new CancellationTokenSource();
            var poller = new Mock<IDevicePoller>();
            poller.Setup(x => x.Poll(It.IsAny<CancellationToken>()))
                .ReturnsAsync(FailureResult());
            var context = CreateWorker(poller: poller.Object);
            context.Worker.OnDelay = _ => cancellation.Cancel();

            await context.Worker.RunAsync(cancellation.Token);

            Assert.That(context.Worker.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(30) }));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Error), Is.False);
            Assert.That(context.Logger.Entries.Last().Message, Does.Contain("Service stopping"));

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_last_poll_cycle_completed_timestamp_seconds")?.Value,
                Is.GreaterThan(0));
        }

        [Test]
        public async Task RunAsync_WhenCancelledDuringDelay_StopsWithoutLoggingError()
        {
            var cancellation = new CancellationTokenSource();
            var poller = new Mock<IDevicePoller>();
            poller.Setup(x => x.Poll(It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult());
            var context = CreateWorker(poller: poller.Object);
            context.Worker.ThrowOnCanceledDelay = true;
            context.Worker.OnDelay = _ => cancellation.Cancel();

            await context.Worker.RunAsync(cancellation.Token);

            Assert.That(context.Worker.Delays, Has.Count.EqualTo(1));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(context.Logger.Entries.Last().Message, Does.Contain("Service stopping"));
        }

        [Test]
        public async Task RunAsync_WhenCancelledDuringPoll_DoesNotCountFailureOrLogError()
        {
            var cancellation = new CancellationTokenSource();
            var poller = new Mock<IDevicePoller>();
            poller.Setup(x => x.Poll(It.IsAny<CancellationToken>()))
                .Returns<CancellationToken>(token =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(token);
                });
            var context = CreateWorker(poller: poller.Object);

            await context.Worker.RunAsync(cancellation.Token);

            Assert.That(context.Worker.CurrentConnectionState, Is.Null);
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.Delays, Is.Empty);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Error), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total"), Is.Null);
            Assert.That(
                samples.FindByMetric("ccu_last_poll_cycle_completed_timestamp_seconds")?.Value,
                Is.GreaterThan(0));
        }

        [Test]
        public async Task RunAsync_WhenPollReturnsCancelled_RecordsCompletedRequestMetricsAndStops()
        {
            var completedAt = DateTimeOffset.FromUnixTimeSeconds(1700000500);
            var cancelledResult = PollResult.Cancelled(new[]
            {
                new PollRequestResult
                {
                    Endpoint = CcuEndpoint.StateAndEvents,
                    Success = true,
                    ApiResponseSuccess = true,
                    Duration = TimeSpan.FromSeconds(2),
                    CompletedAt = completedAt,
                    HttpStatusCode = HttpStatusCode.OK,
                    CcuStatusCode = CMon.Models.Ccu.StatusCode.Ok
                }
            });

            var poller = new Mock<IDevicePoller>();
            poller.Setup(x => x.Poll(It.IsAny<CancellationToken>()))
                .ReturnsAsync(cancelledResult);
            var context = CreateWorker(poller: poller.Object);

            await context.Worker.RunAsync(CancellationToken.None);

            Assert.That(context.Worker.Delays, Is.Empty);
            Assert.That(context.Worker.CurrentConnectionState, Is.Null);
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(completedAt.ToUnixTimeSeconds()));
            Assert.That(
                samples.FindByMetric("ccu_last_poll_cycle_completed_timestamp_seconds")?.Value,
                Is.GreaterThan(0));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total"), Is.Null);
        }

        [Test]
        public async Task RunAsync_WhenProcessingResultThrows_ContinuesLoopAndUpdatesCompletedTimestamp()
        {
            var cancellation = new CancellationTokenSource();
            var poller = new Mock<IDevicePoller>();
            poller.Setup(x => x.Poll(It.IsAny<CancellationToken>()))
                .ReturnsAsync((PollResult)null);
            var context = CreateWorker(poller: poller.Object);
            context.Worker.OnDelay = _ => cancellation.Cancel();

            await context.Worker.RunAsync(cancellation.Token);

            Assert.That(context.Worker.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(30) }));
            Assert.That(context.Logger.Entries.Any(x =>
                x.Level == LogLevel.Error
                && x.Message.Contains("Unexpected error while processing CCU API polling result")), Is.True);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_last_poll_cycle_completed_timestamp_seconds")?.Value,
                Is.GreaterThan(0));
        }

        [Test]
        public async Task RunAsync_RecoversAutomaticallyAfterSeriesOfFailures()
        {
            var cancellation = new CancellationTokenSource();
            var delaysObserved = 0;
            var poller = new Mock<IDevicePoller>();
            poller.SetupSequence(x => x.Poll(It.IsAny<CancellationToken>()))
                .ReturnsAsync(FailureResult())
                .ReturnsAsync(FailureResult())
                .ReturnsAsync(FailureResult())
                .ReturnsAsync(SuccessResult());
            var context = CreateWorker(poller: poller.Object);
            context.Worker.OnDelay = _ =>
            {
                delaysObserved++;
                if (delaysObserved == 4)
                {
                    cancellation.Cancel();
                }
            };

            await context.Worker.RunAsync(cancellation.Token);

            Assert.That(context.Worker.Delays, Has.Count.EqualTo(4));
            Assert.That(context.Worker.Delays[0], Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(context.Worker.Delays[1], Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Worker.Delays[2], Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Worker.Delays[3], Is.GreaterThan(TimeSpan.Zero));
            Assert.That(context.Worker.Delays[3], Is.LessThanOrEqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(context.Logger.Entries.Any(x =>
                x.Level == LogLevel.Debug && x.Message.Contains("availability restored")), Is.True);
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_poll_cycles_total", ("result", "success"))?.Value,
                Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_poll_cycles_total", ("result", "failure"))?.Value,
                Is.EqualTo(3));
        }

        [Test]
        public void ProcessPollResult_LongOutage_DoesNotWarnBeforeConfiguredThreshold()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(179).AddSeconds(59));

            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection unavailable for")),
                Is.False);
        }

        [Test]
        public void ProcessPollResult_LongOutage_WarnsAtConfiguredIntervalWithTotalDuration()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(180));

            var warning = context.Logger.Entries.Single(x =>
                x.Level == LogLevel.Warning
                && x.Message.Contains("CCU connection unavailable for"));
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
            Assert.That(warning.Message, Is.EqualTo("CCU connection unavailable for 3h 0m"));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Error), Is.False);
        }

        [Test]
        public void ProcessPollResult_LongOutage_RepeatsWarningsAtEachIntervalWithoutDuplicates()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(180));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(181));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(359).AddSeconds(30));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(360));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(540));

            var warnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection unavailable for"))
                .ToList();

            Assert.That(warnings, Has.Count.EqualTo(3));
            Assert.That(
                warnings.Select(x => x.GetProperty("UnavailableDuration")),
                Is.EqualTo(new object[] { "3h 0m", "6h 0m", "9h 0m" }));
        }

        [Test]
        public void ProcessPollResult_LongOutage_SkippedIntervalsEmitOnlyOneWarningPerCheck()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(900));

            var first = context.Logger.Entries.Where(x =>
                x.Level == LogLevel.Warning
                && x.Message.Contains("CCU connection unavailable for")).ToList();
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(first[0].GetProperty("UnavailableDuration"), Is.EqualTo("15h 0m"));

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(901));
            Assert.That(
                context.Logger.Entries.Count(x =>
                    x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection unavailable for")),
                Is.EqualTo(1));

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(1080));
            var warnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection unavailable for"))
                .ToList();
            Assert.That(warnings, Has.Count.EqualTo(2));
            Assert.That(warnings[1].GetProperty("UnavailableDuration"), Is.EqualTo("18h 0m"));
        }

        [Test]
        public void ProcessPollResult_ShortOutage_resetsTimerWithoutRestoreWarning()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(15));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(60));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(61));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(200));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(201));

            Assert.That(
                context.Logger.Entries.Any(x =>
                    x.Message.Contains("CCU connection unavailable for")
                    || x.Message.Contains("CCU connection restored after")),
                Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
        }

        [Test]
        public void ProcessPollResult_PartialSuccess_ResetsConnectionLossTimer()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(PartialResult(), TimeSpan.Zero, start.AddMinutes(100));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(200));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(280));

            var warnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection unavailable for"))
                .ToList();

            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0].GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection restored after")),
                Is.False);
        }

        [Test]
        public void ProcessPollResult_LongOutageRecovery_LogsOneRestoreWarningAndResetsState()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(180));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(240));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(241));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(420));
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(421));

            var restoreWarnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection restored after"))
                .ToList();
            Assert.That(restoreWarnings, Has.Count.EqualTo(1));
            Assert.That(restoreWarnings[0].GetProperty("UnavailableDuration"), Is.EqualTo("4h 0m"));

            var unavailableWarnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning
                    && x.Message.Contains("CCU connection unavailable for"))
                .ToList();
            Assert.That(unavailableWarnings, Has.Count.EqualTo(2));
            Assert.That(unavailableWarnings[0].GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
            Assert.That(unavailableWarnings[1].GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
        }

        [Test]
        public void ProcessPollResult_StartupUnavailable_TracksFromMonitoringStart()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(180));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(240));

            var warnings = context.Logger.Entries
                .Where(x => x.Level == LogLevel.Warning)
                .ToList();
            Assert.That(warnings, Has.Count.EqualTo(2));
            Assert.That(warnings[0].Message, Is.EqualTo("CCU connection unavailable for 3h 0m"));
            Assert.That(warnings[1].Message, Is.EqualTo("CCU connection restored after 4h 0m"));
        }

        [TestCase(0)]
        [TestCase(-5)]
        public void ProcessPollResult_DisabledConnectionLossNotifications_ProduceNoWarnings(int warningMinutes)
        {
            var context = CreateWorker(options => options.ConnectionLossWarningMinutes = warningMinutes);
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(1000));
            context.Worker.ProcessPollResult(SuccessResult(), TimeSpan.Zero, start.AddMinutes(1001));

            Assert.That(context.Logger.Entries.Any(x => x.Level >= LogLevel.Warning), Is.False);
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection")),
                Is.False);
        }

        [Test]
        public void ProcessPollResult_CustomConnectionLossWarningMinutes_UsesConfiguredInterval()
        {
            var context = CreateWorker(options => options.ConnectionLossWarningMinutes = 2);
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(1).AddSeconds(59));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(2));

            var warning = context.Logger.Entries.Single(x =>
                x.Level == LogLevel.Warning
                && x.Message.Contains("CCU connection unavailable for"));
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("2m"));
        }

        [Test]
        public void ProcessPollResult_LongOutageRecovery_UsesFirstSuccessfulResponseTimeForDuration()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);
            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(180));

            var recovery = PollResult.Success(new[]
            {
                Request(
                    CcuEndpoint.StateAndEvents,
                    true,
                    completedAt: start.AddMinutes(200)),
                Request(
                    CcuEndpoint.ControlPoll,
                    true,
                    completedAt: start.AddMinutes(230))
            });
            context.Worker.ProcessPollResult(recovery, TimeSpan.Zero, start.AddMinutes(240));

            var restoreWarning = context.Logger.Entries.Single(x =>
                x.Level == LogLevel.Warning
                && x.Message.Contains("CCU connection restored after"));
            Assert.That(restoreWarning.GetProperty("UnavailableDuration"), Is.EqualTo("3h 20m"));

            context.Logger.Entries.Clear();

            context.Worker.ProcessPollResult(
                FailureResult(),
                TimeSpan.Zero,
                start.AddMinutes(409).AddSeconds(59));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(410));
            var warning = context.Logger.Entries.Single(x => x.Level == LogLevel.Warning);
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
        }

        [Test]
        public void ProcessPollResult_AuxiliarySuccessfulResponse_ResetsConnectionLossTimer()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);

            var result = PollResult.Failed(
                new[]
                {
                    Request(
                        CcuEndpoint.StateAndEvents,
                        false,
                        PollFailureReason.Timeout,
                        new TaskCanceledException("timeout"))
                },
                new[]
                {
                    Request(
                        CcuEndpoint.ProfilesInitial,
                        true,
                        completedAt: start.AddMinutes(100))
                });
            context.Worker.ProcessPollResult(result, TimeSpan.Zero, start.AddMinutes(110));

            context.Worker.ProcessPollResult(
                FailureResult(),
                TimeSpan.Zero,
                start.AddMinutes(279).AddSeconds(59));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(280));

            var warning = context.Logger.Entries.Single(x => x.Level == LogLevel.Warning);
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection restored after")),
                Is.False);
        }

        [Test]
        public void ProcessPollResult_ApiResponseSuccessWithProcessingFailure_ResetsConnectionLossTimer()
        {
            var context = CreateWorker();
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start);

            var processingFailure = PollResult.Failed(new[]
            {
                new PollRequestResult
                {
                    Endpoint = CcuEndpoint.StateAndEvents,
                    Success = false,
                    ApiResponseSuccess = true,
                    Duration = TimeSpan.FromSeconds(1),
                    CompletedAt = start.AddMinutes(100),
                    FailureReason = PollFailureReason.Unexpected,
                    Exception = new NullReferenceException("processing bug")
                }
            });
            context.Worker.ProcessPollResult(
                processingFailure,
                TimeSpan.Zero,
                start.AddMinutes(110));
            context.Logger.Entries.Clear();

            context.Worker.ProcessPollResult(
                FailureResult(),
                TimeSpan.Zero,
                start.AddMinutes(279).AddSeconds(59));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);

            context.Worker.ProcessPollResult(FailureResult(), TimeSpan.Zero, start.AddMinutes(280));

            var warning = context.Logger.Entries.Single(x => x.Level == LogLevel.Warning);
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("3h 0m"));
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection restored after")),
                Is.False);
        }

        [Test]
        public void ProcessPollResult_SuccessfulResponseAtCycleStart_WarnsWhenThresholdElapsedByCycleEnd()
        {
            var context = CreateWorker(options => options.ConnectionLossWarningMinutes = 1);
            var start = DateTimeOffset.FromUnixTimeSeconds(1700000000);
            var cycleCompletedAt = start.AddSeconds(65);

            var result = PollResult.Partial(new[]
            {
                Request(
                    CcuEndpoint.StateAndEvents,
                    true,
                    completedAt: start),
                Request(
                    CcuEndpoint.ControlPoll,
                    false,
                    PollFailureReason.Timeout,
                    new TaskCanceledException("timeout"),
                    completedAt: cycleCompletedAt)
            });

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(65), cycleCompletedAt);

            var warning = context.Logger.Entries.Single(x =>
                x.Level == LogLevel.Warning
                && x.Message.Contains("CCU connection unavailable for"));
            Assert.That(warning.GetProperty("UnavailableDuration"), Is.EqualTo("1m 5s"));
            Assert.That(
                context.Logger.Entries.Any(x => x.Message.Contains("CCU connection restored after")),
                Is.False);
        }

        private static PollResult SuccessResult(params PollRequestResult[] auxiliaryRequests)
        {
            return PollResult.Success(
                new[]
                {
                    Request(CcuEndpoint.StateAndEvents, true),
                    Request(CcuEndpoint.ControlPoll, true)
                },
                auxiliaryRequests);
        }

        private static PollResult FailureResult(
            PollFailureReason reason = PollFailureReason.Timeout,
            Exception exception = null)
        {
            return PollResult.Failed(new[]
            {
                Request(CcuEndpoint.StateAndEvents, false, reason, exception ?? new TaskCanceledException("timeout"))
            });
        }

        private static PollResult PartialResult()
        {
            return PollResult.Partial(new[]
            {
                Request(CcuEndpoint.StateAndEvents, true),
                Request(
                    CcuEndpoint.ControlPoll,
                    false,
                    PollFailureReason.Timeout,
                    new TaskCanceledException("timeout"))
            });
        }

        private static PollRequestResult Request(
            CcuEndpoint endpoint,
            bool success,
            PollFailureReason? reason = null,
            Exception exception = null,
            DateTimeOffset? completedAt = null)
        {
            return new PollRequestResult
            {
                Endpoint = endpoint,
                Success = success,
                ApiResponseSuccess = success,
                Duration = TimeSpan.FromSeconds(1),
                CompletedAt = completedAt,
                FailureReason = reason,
                Exception = exception,
                HttpStatusCode = success ? HttpStatusCode.OK : null,
                CcuStatusCode = success ? CMon.Models.Ccu.StatusCode.Ok : null
            };
        }

        private static PollRequestResult AuxiliaryRequest(
            CcuEndpoint endpoint,
            bool success,
            PollFailureReason? reason = null,
            Exception exception = null)
        {
            return Request(endpoint, success, reason, exception);
        }

        private static WorkerContext CreateWorker(
            Action<AppOptions> configure = null,
            IDevicePoller poller = null)
        {
            var options = new AppOptions();
            configure?.Invoke(options);

            var registry = new CollectorRegistry();
            var metricFactory = new MetricFactory(registry);
            var logger = new TestLogger<PollingWorker>();

            var provider = new Mock<IServiceProvider>();
            if (poller != null)
            {
                provider.Setup(x => x.GetService(typeof(IDevicePoller))).Returns(poller);
            }

            var worker = new TestPollingWorker(
                logger,
                Options.Create(options),
                provider.Object,
                metricFactory);

            return new WorkerContext(worker, registry, logger);
        }

        private sealed class WorkerContext
        {
            public WorkerContext(
                TestPollingWorker worker,
                CollectorRegistry registry,
                TestLogger<PollingWorker> logger)
            {
                Worker = worker;
                Registry = registry;
                Logger = logger;
            }

            public TestPollingWorker Worker { get; }

            public CollectorRegistry Registry { get; }

            public TestLogger<PollingWorker> Logger { get; }
        }

        private sealed class TestPollingWorker : PollingWorker
        {
            public TestPollingWorker(
                ILogger<PollingWorker> logger,
                IOptions<AppOptions> options,
                IServiceProvider serviceProvider,
                IMetricFactory metricFactory)
                : base(logger, options, serviceProvider, metricFactory)
            {
            }

            public List<TimeSpan> Delays { get; } = new List<TimeSpan>();

            public Action<TimeSpan> OnDelay { get; set; }

            public bool ThrowOnCanceledDelay { get; set; }

            protected override Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                Delays.Add(delay);
                OnDelay?.Invoke(delay);

                if (ThrowOnCanceledDelay && cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled(cancellationToken);
                }

                return Task.CompletedTask;
            }
        }
    }
}
