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
            Assert.That(options.MaxPollIntervalSeconds, Is.EqualTo(120));
            Assert.That(options.HttpTimeoutSeconds, Is.EqualTo(30));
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
            Assert.That(
                context.Logger.Entries.Any(x => x.Level >= LogLevel.Information),
                Is.False);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "online"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "degraded"))?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "unavailable"))?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total", ("result", "success"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_poll_interval_seconds")?.Value, Is.EqualTo(15));
            Assert.That(samples.FindByMetric("ccu_consecutive_failures")?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_last_full_success_timestamp_seconds")?.Value, Is.EqualTo(1700000000));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "ControlPoll"))?.Value,
                Is.EqualTo(1700000000));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(1700000000));
            Assert.That(samples.FindByMetric("ccu_request_failures_total"), Is.Null);
        }

        [Test]
        public async Task ProcessPollResult_Failure_UpdatesFailureAndDurationMetrics()
        {
            var context = CreateWorker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

            context.Worker.ProcessPollResult(
                FailureResult(PollFailureReason.Timeout, new TaskCanceledException("timeout")),
                TimeSpan.FromSeconds(31),
                now);

            var (samples, types) = await MetricsTestHelper.CollectAsync(context.Registry);

            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "degraded"))?.Value, Is.EqualTo(1));
            Assert.That(samples.FindByMetric("ccu_connection_state", ("state", "online"))?.Value, Is.EqualTo(0));
            Assert.That(samples.FindByMetric("ccu_poll_cycles_total", ("result", "failure"))?.Value, Is.EqualTo(1));
            Assert.That(
                samples.FindByMetric("ccu_request_failures_total", ("endpoint", "ControlPoll"), ("reason", "timeout"))?.Value,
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

            var transition1 = context.Logger.Entries.Last(x => x.Level == LogLevel.Warning);
            Assert.That(transition1.GetProperty("PreviousState"), Is.EqualTo("Online"));
            Assert.That(transition1.GetProperty("State"), Is.EqualTo("Degraded"));
            Assert.That(transition1.GetProperty("Endpoint"), Is.EqualTo("ControlPoll"));
            Assert.That(transition1.GetProperty("FailureReason"), Is.EqualTo("Timeout"));
            Assert.That(transition1.GetProperty("ConsecutiveFailures"), Is.EqualTo(1));
            Assert.That(transition1.GetProperty("PollIntervalSeconds"), Is.EqualTo(30d));
            Assert.That(transition1.Exception, Is.TypeOf<TaskCanceledException>());

            context.Logger.Entries.Clear();

            var delay2 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(50));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(2));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(delay2, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Warning), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Debug), Is.True);

            context.Logger.Entries.Clear();

            var delay3 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(110));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Unavailable));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(120)));
            Assert.That(delay3, Is.EqualTo(TimeSpan.FromSeconds(120)));
            Assert.That(context.Logger.Entries.Count(x => x.Level == LogLevel.Error), Is.EqualTo(1));
            Assert.That(context.Logger.Entries.Last(x => x.Level == LogLevel.Error).GetProperty("State"), Is.EqualTo("Unavailable"));

            context.Logger.Entries.Clear();

            var delay4 = context.Worker.ProcessPollResult(failure, TimeSpan.FromSeconds(1), start.AddSeconds(230));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Unavailable));
            Assert.That(delay4, Is.EqualTo(TimeSpan.FromSeconds(120)));
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Error), Is.False);
            Assert.That(context.Logger.Entries.Any(x => x.Level == LogLevel.Debug), Is.True);

            context.Logger.Entries.Clear();

            var partial = PartialResult();
            var delay5 = context.Worker.ProcessPollResult(partial, TimeSpan.FromSeconds(3), start.AddSeconds(351));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(5));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(delay5, Is.EqualTo(TimeSpan.FromSeconds(120)));
            Assert.That(context.Logger.Entries.Count(x => x.Level == LogLevel.Warning), Is.EqualTo(1));
            Assert.That(
                context.Logger.Entries.Last(x => x.Level == LogLevel.Warning).GetProperty("PreviousState"),
                Is.EqualTo("Unavailable"));
            Assert.That(
                context.Logger.Entries.Last(x => x.Level == LogLevel.Warning).GetProperty("State"),
                Is.EqualTo("Degraded"));

            context.Logger.Entries.Clear();

            var recovery = SuccessResult();
            var delay6 = context.Worker.ProcessPollResult(recovery, TimeSpan.FromSeconds(5), start.AddSeconds(400));
            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Online));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(0));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(delay6, Is.EqualTo(TimeSpan.FromSeconds(10)));

            var recoveryLog = context.Logger.Entries.Single(x => x.Level == LogLevel.Information && x.Message.Contains("restored"));
            Assert.That(recoveryLog.GetProperty("PreviousState"), Is.EqualTo("Degraded"));
            Assert.That(recoveryLog.GetProperty("State"), Is.EqualTo("Online"));
            Assert.That(recoveryLog.GetProperty("FailureDurationSeconds"), Is.EqualTo(384d));
            Assert.That(recoveryLog.GetProperty("FailedCycles"), Is.EqualTo(5));
            Assert.That(recoveryLog.GetProperty("LastEndpoint"), Is.EqualTo("StateAndEvents"));
            Assert.That(recoveryLog.GetProperty("LastFailureReason"), Is.EqualTo("Timeout"));
        }

        [Test]
        public async Task ProcessPollResult_SuccessTimestampUsesRequestCompletionTime()
        {
            var context = CreateWorker();
            var completedAt = DateTimeOffset.FromUnixTimeSeconds(1700000100);
            var cycleCompletedAt = DateTimeOffset.FromUnixTimeSeconds(1700000120);

            var result = PollResult.Success(new[]
            {
                new PollRequestResult
                {
                    Endpoint = CcuEndpoint.ControlPoll,
                    Success = true,
                    Duration = TimeSpan.FromSeconds(1),
                    CompletedAt = completedAt
                },
                Request(CcuEndpoint.StateAndEvents, true)
            });

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(3), cycleCompletedAt);

            var (samples, _) = await MetricsTestHelper.CollectAsync(context.Registry);
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "ControlPoll"))?.Value,
                Is.EqualTo(completedAt.ToUnixTimeSeconds()));
            Assert.That(
                samples.FindByMetric("ccu_last_success_timestamp_seconds", ("endpoint", "StateAndEvents"))?.Value,
                Is.EqualTo(cycleCompletedAt.ToUnixTimeSeconds()));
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
                    Endpoint = CcuEndpoint.ControlPoll,
                    Success = false,
                    ApiResponseSuccess = true,
                    Duration = TimeSpan.FromSeconds(1),
                    FailureReason = PollFailureReason.Unexpected,
                    Exception = new NullReferenceException("processing bug")
                }
            });

            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(15));
            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(45));
            context.Worker.ProcessPollResult(result, TimeSpan.FromSeconds(1), now.AddSeconds(105));

            Assert.That(context.Worker.CurrentConnectionState, Is.EqualTo(ConnectionState.Degraded));
            Assert.That(context.Worker.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(context.Worker.ConsecutiveFullFailures, Is.EqualTo(0));
            Assert.That(context.Worker.CurrentPollInterval, Is.EqualTo(TimeSpan.FromSeconds(120)));
        }

        [Test]
        public void ProcessPollResult_BackoffIsCappedByConfiguration()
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
        public async Task RunAsync_UsesFullBackoffDelayAfterFailedCycleAndStopsWithoutErrorOnCancellation()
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
        }

        private static PollResult SuccessResult()
        {
            return PollResult.Success(new[]
            {
                Request(CcuEndpoint.ControlPoll, true),
                Request(CcuEndpoint.StateAndEvents, true)
            });
        }

        private static PollResult FailureResult(
            PollFailureReason reason = PollFailureReason.Timeout,
            Exception exception = null)
        {
            return PollResult.Failed(new[]
            {
                Request(CcuEndpoint.ControlPoll, false, reason, exception ?? new TaskCanceledException("timeout"))
            });
        }

        private static PollResult PartialResult()
        {
            return PollResult.Partial(new[]
            {
                Request(CcuEndpoint.ControlPoll, true),
                Request(CcuEndpoint.StateAndEvents, false, PollFailureReason.Timeout, new TaskCanceledException("timeout"))
            });
        }

        private static PollRequestResult Request(
            CcuEndpoint endpoint,
            bool success,
            PollFailureReason? reason = null,
            Exception exception = null)
        {
            return new PollRequestResult
            {
                Endpoint = endpoint,
                Success = success,
                Duration = TimeSpan.FromSeconds(1),
                FailureReason = reason,
                Exception = exception,
                HttpStatusCode = success ? HttpStatusCode.OK : null,
                CcuStatusCode = success ? CMon.Models.Ccu.StatusCode.Ok : null
            };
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
                IOptions<AppOptions> settings,
                IServiceProvider serviceProvider,
                IMetricFactory metricFactory)
                : base(logger, settings, serviceProvider, metricFactory)
            {
            }

            public List<TimeSpan> Delays { get; } = new List<TimeSpan>();

            public Action<TimeSpan> OnDelay { get; set; }

            protected override Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                Delays.Add(delay);
                OnDelay?.Invoke(delay);
                return Task.CompletedTask;
            }
        }
    }
}
