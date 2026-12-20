using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prometheus.Client;

namespace CMon.Services
{
    public class PollingWorker : BackgroundService
    {
        private const string TransitionMessageTemplate =
            "CCU API availability changed from {PreviousState} to {State}: endpoint {Endpoint}, failure reason {FailureReason}, consecutive failures {ConsecutiveFailures}, next poll interval {PollIntervalSeconds} s, HTTP status {HttpStatusCode}, CCU status {CcuStatusCode}, status description {StatusDescription}";

        private const string RepeatedFailureMessageTemplate =
            "CCU API polling failed while state remains {State}: endpoint {Endpoint}, failure reason {FailureReason}, consecutive failures {ConsecutiveFailures}, next poll interval {PollIntervalSeconds} s, HTTP status {HttpStatusCode}, CCU status {CcuStatusCode}, status description {StatusDescription}";

        private const string RecoveryMessageTemplate =
            "CCU API availability restored: state changed from {PreviousState} to {State}; failure duration {FailureDurationSeconds} s, failed cycles {FailedCycles}, last endpoint {LastEndpoint}, last failure reason {LastFailureReason}, last error {LastErrorMessage}, HTTP status {LastHttpStatusCode}, CCU status {LastCcuStatusCode}";

        private const string ProfilesFailureMessageTemplate =
            "CCU profiles initialization request failed: endpoint {Endpoint}, failure reason {FailureReason}, consecutive failures {ConsecutiveFailures}, HTTP status {HttpStatusCode}, CCU status {CcuStatusCode}, status description {StatusDescription}";

        private const string ProfilesRecoveryMessageTemplate =
            "CCU profiles initialization recovered: endpoint {Endpoint}, failed attempts {FailedAttempts}, failure duration {FailureDurationSeconds} s";

        private static readonly double[] RequestDurationBuckets =
        {
            0.25, 0.5, 1, 2, 5, 10, 20, 30, 45, 60, 120
        };

        private const int MinIntervalSeconds = 1;
        private const int MaxIntervalSeconds = 86400;

        private static readonly ConnectionState[] ConnectionStates =
        {
            ConnectionState.Online,
            ConnectionState.Degraded,
            ConnectionState.Unavailable
        };

        private readonly ILogger<PollingWorker> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly TimeSpan _basePollInterval;
        private readonly TimeSpan _partialPollInterval;
        private readonly TimeSpan _maxPollInterval;

        private readonly IMetricFamily<IGauge> _connectionStateMetric;
        private readonly IMetricFamily<ICounter> _pollCyclesMetric;
        private readonly IMetricFamily<ICounter> _requestFailuresMetric;
        private readonly IMetricFamily<IGauge> _lastSuccessTimestampMetric;
        private readonly IGauge _lastFullSuccessTimestampMetric;
        private readonly IGauge _lastPollCycleCompletedTimestampMetric;
        private readonly IMetricFamily<IHistogram> _requestDurationMetric;
        private readonly IGauge _consecutiveFailuresMetric;
        private readonly IGauge _pollIntervalMetric;

        private ConnectionState? _connectionState;
        private int _consecutiveFailures;
        private int _consecutiveFullFailures;
        private int _backoffFailures;
        private TimeSpan _pollInterval;
        private DateTimeOffset? _notOnlineSince;
        private PollRequestResult _lastFailure;
        private bool _profileFailureActive;
        private int _profileFailures;
        private DateTimeOffset? _profileFailureSince;

        public PollingWorker(
            ILogger<PollingWorker> logger,
            IOptions<AppOptions> settings,
            IServiceProvider serviceProvider,
            IMetricFactory metricFactory)
        {
            _logger = logger;
            _serviceProvider = serviceProvider;
            var baseSeconds = Math.Clamp(settings.Value.PollSeconds, MinIntervalSeconds, MaxIntervalSeconds);
            var maxSeconds = Math.Clamp(settings.Value.MaxPollIntervalSeconds, baseSeconds, MaxIntervalSeconds);
            _basePollInterval = TimeSpan.FromSeconds(baseSeconds);
            _maxPollInterval = TimeSpan.FromSeconds(maxSeconds);
            _partialPollInterval = TimeSpan.FromSeconds(
                Math.Min(_basePollInterval.TotalSeconds * 2, _maxPollInterval.TotalSeconds));
            _pollInterval = _basePollInterval;

            _connectionStateMetric = metricFactory.CreateGauge(
                "ccu_connection_state",
                "Current CCU API availability state: 1 for the current state, 0 for others.",
                new[] { "state" });
            _pollCyclesMetric = metricFactory.CreateCounter(
                "ccu_poll_cycles_total",
                "Total number of CCU API polling cycles by result.",
                new[] { "result" });
            _requestFailuresMetric = metricFactory.CreateCounter(
                "ccu_request_failures_total",
                "Total number of failed CCU API requests by endpoint and reason.",
                new[] { "endpoint", "reason" });
            _lastSuccessTimestampMetric = metricFactory.CreateGauge(
                "ccu_last_success_timestamp_seconds",
                "Unix timestamp of the last successful CCU API request by endpoint.",
                new[] { "endpoint" });
            _lastFullSuccessTimestampMetric = metricFactory.CreateGauge(
                "ccu_last_full_success_timestamp_seconds",
                "Unix timestamp of the last fully successful CCU API polling cycle.");
            _lastPollCycleCompletedTimestampMetric = metricFactory.CreateGauge(
                "ccu_last_poll_cycle_completed_timestamp_seconds",
                "Unix timestamp of the last completed CCU API polling cycle, including failed cycles.");
            _requestDurationMetric = metricFactory.CreateHistogram(
                "ccu_request_duration_seconds",
                "CCU API request duration in seconds.",
                RequestDurationBuckets,
                new[] { "endpoint", "result" });
            _consecutiveFailuresMetric = metricFactory.CreateGauge(
                "ccu_consecutive_failures",
                "Number of consecutive failed CCU API polling cycles.");
            _pollIntervalMetric = metricFactory.CreateGauge(
                "ccu_poll_interval_seconds",
                "Current adaptive CCU API polling interval in seconds.");

            _consecutiveFailuresMetric.Set(0);
            _pollIntervalMetric.Set(_basePollInterval.TotalSeconds);

            foreach (var state in ConnectionStates)
            {
                _connectionStateMetric.WithLabels(ToStateLabel(state)).Set(0);
            }
        }

        public ConnectionState? CurrentConnectionState => _connectionState;

        public int ConsecutiveFailures => _consecutiveFailures;

        public int ConsecutiveFullFailures => _consecutiveFullFailures;

        public TimeSpan CurrentPollInterval => _pollInterval;

        protected override Task ExecuteAsync(CancellationToken cancellationToken)
        {
            return RunAsync(cancellationToken);
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation(
                "Service starting, poll interval {PollIntervalSeconds} s.",
                _basePollInterval.TotalSeconds);

            while (cancellationToken.IsCancellationRequested == false)
            {
                var stopwatch = Stopwatch.StartNew();
                PollResult result = null;
                var logFailure = true;
                var delay = TimeSpan.Zero;

                try
                {
                    try
                    {
                        var poller = _serviceProvider.GetRequiredService<IDevicePoller>();
                        result = await poller.Poll(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unexpected error during CCU API polling cycle.");
                        result = PollResult.Unexpected(ex);
                        logFailure = false;
                    }

                    stopwatch.Stop();

                    try
                    {
                        delay = ProcessPollResult(result, stopwatch.Elapsed, DateTimeOffset.UtcNow, logFailure);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unexpected error while processing CCU API polling result.");
                        delay = _partialPollInterval;
                    }

                    if (result != null && result.Outcome == PollOutcome.Cancelled)
                    {
                        break;
                    }
                }
                finally
                {
                    _lastPollCycleCompletedTimestampMetric.Set(ToUnixSeconds(DateTimeOffset.UtcNow));
                }

                await DelayAfterCycleAsync(delay, cancellationToken);
            }

            _logger.LogInformation("Service stopping.");
        }

        private async Task DelayAfterCycleAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Service sleeping for {DelaySeconds} s.", delay.TotalSeconds);
            }

            try
            {
                await DelayAsync(delay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stopping the application is not a polling error.
            }
        }

        protected virtual Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            return Task.Delay(delay, cancellationToken);
        }

        public TimeSpan ProcessPollResult(
            PollResult result,
            TimeSpan elapsed,
            DateTimeOffset now,
            bool logFailure = true)
        {
            RecordRequestMetrics(result, now);
            LogAuxiliaryResults(result, now);

            if (result.Outcome == PollOutcome.Cancelled)
            {
                return TimeSpan.Zero;
            }

            var allExecutedRequestsSucceeded = result.Outcome == PollOutcome.Success
                && AllRequestsSucceeded(result.AuxiliaryRequests);
            var anyExecutedRequestSucceeded = HasAnySuccessfulRequest(result.Requests)
                || HasAnySuccessfulRequest(result.AuxiliaryRequests);

            if (result.Outcome == PollOutcome.Success)
            {
                var previousState = _connectionState;
                var failedCycles = _consecutiveFailures;
                var failureDurationSeconds = _notOnlineSince.HasValue
                    ? Math.Max(0d, (now - _notOnlineSince.Value).TotalSeconds)
                    : 0d;
                var lastFailure = _lastFailure;

                _consecutiveFailures = 0;
                _consecutiveFullFailures = 0;
                _backoffFailures = 0;
                _pollInterval = _basePollInterval;
                _connectionState = ConnectionState.Online;
                _notOnlineSince = null;
                _lastFailure = null;

                if (allExecutedRequestsSucceeded)
                {
                    _lastFullSuccessTimestampMetric.Set(ToUnixSeconds(now));
                }

                if (previousState is ConnectionState.Degraded or ConnectionState.Unavailable)
                {
                    _logger.LogInformation(
                        RecoveryMessageTemplate,
                        previousState.Value.ToString(),
                        ConnectionState.Online.ToString(),
                        failureDurationSeconds,
                        failedCycles,
                        lastFailure?.Endpoint.ToString(),
                        lastFailure?.FailureReason?.ToString(),
                        lastFailure?.Exception?.Message,
                        lastFailure?.HttpStatusCode?.ToString(),
                        lastFailure?.CcuStatusCode?.ToString());
                }
                else if (previousState == null)
                {
                    _logger.LogDebug(
                        "CCU API initial poll succeeded, state is {State}.",
                        ConnectionState.Online.ToString());
                }

                _pollCyclesMetric
                    .WithLabels(allExecutedRequestsSucceeded ? "success" : "partial")
                    .Inc();
                UpdateStateMetrics(ConnectionState.Online);

                var successDelay = _basePollInterval - elapsed;
                return successDelay > TimeSpan.Zero ? successDelay : TimeSpan.Zero;
            }

            var previous = _connectionState;
            var failedRequest = result.FailedRequest;
            var partial = result.Outcome == PollOutcome.Partial;
            var hasSuccessfulResponse = result.HasSuccessfulResponse;

            _consecutiveFailures++;
            if (hasSuccessfulResponse)
            {
                _consecutiveFullFailures = 0;
            }
            else
            {
                _consecutiveFullFailures++;
            }

            if (partial)
            {
                _backoffFailures = 0;
                _pollInterval = _partialPollInterval;
            }
            else
            {
                _backoffFailures++;
                _pollInterval = CalculateBackoffInterval(_backoffFailures);
            }

            _lastFailure = failedRequest ?? _lastFailure;
            if (_notOnlineSince == null)
            {
                _notOnlineSince = now;
            }

            ConnectionState nextState;

            if (partial || hasSuccessfulResponse)
            {
                nextState = ConnectionState.Degraded;
            }
            else if (previous == ConnectionState.Unavailable)
            {
                nextState = ConnectionState.Unavailable;
            }
            else
            {
                nextState = _consecutiveFullFailures >= 3
                    ? ConnectionState.Unavailable
                    : ConnectionState.Degraded;
            }

            _connectionState = nextState;

            var stateChanged = previous != nextState;

            if (stateChanged)
            {
                var exception = logFailure ? failedRequest?.Exception ?? result.Exception : null;

                if (nextState == ConnectionState.Unavailable)
                {
                    _logger.LogError(
                        exception,
                        TransitionMessageTemplate,
                        previous?.ToString() ?? "Unknown",
                        nextState.ToString(),
                        failedRequest?.Endpoint.ToString(),
                        failedRequest?.FailureReason?.ToString(),
                        _consecutiveFailures,
                        _pollInterval.TotalSeconds,
                        failedRequest?.HttpStatusCode?.ToString(),
                        failedRequest?.CcuStatusCode?.ToString(),
                        failedRequest?.StatusDescription);
                }
                else
                {
                    _logger.LogWarning(
                        exception,
                        TransitionMessageTemplate,
                        previous?.ToString() ?? "Unknown",
                        nextState.ToString(),
                        failedRequest?.Endpoint.ToString(),
                        failedRequest?.FailureReason?.ToString(),
                        _consecutiveFailures,
                        _pollInterval.TotalSeconds,
                        failedRequest?.HttpStatusCode?.ToString(),
                        failedRequest?.CcuStatusCode?.ToString(),
                        failedRequest?.StatusDescription);
                }
            }
            else if (logFailure)
            {
                var exception = failedRequest?.Exception ?? result.Exception;

                if (IsExpectedFailure(failedRequest))
                {
                    _logger.LogDebug(
                        exception,
                        RepeatedFailureMessageTemplate,
                        nextState.ToString(),
                        failedRequest?.Endpoint.ToString(),
                        failedRequest?.FailureReason?.ToString(),
                        _consecutiveFailures,
                        _pollInterval.TotalSeconds,
                        failedRequest?.HttpStatusCode?.ToString(),
                        failedRequest?.CcuStatusCode?.ToString(),
                        failedRequest?.StatusDescription);
                }
                else
                {
                    _logger.LogError(
                        exception,
                        RepeatedFailureMessageTemplate,
                        nextState.ToString(),
                        failedRequest?.Endpoint.ToString(),
                        failedRequest?.FailureReason?.ToString(),
                        _consecutiveFailures,
                        _pollInterval.TotalSeconds,
                        failedRequest?.HttpStatusCode?.ToString(),
                        failedRequest?.CcuStatusCode?.ToString(),
                        failedRequest?.StatusDescription);
                }
            }

            _pollCyclesMetric
                .WithLabels(ToCycleResultLabel(allExecutedRequestsSucceeded, anyExecutedRequestSucceeded))
                .Inc();
            UpdateStateMetrics(nextState);

            if (partial)
            {
                var partialDelay = _partialPollInterval - elapsed;
                return partialDelay > TimeSpan.Zero ? partialDelay : TimeSpan.Zero;
            }

            return _pollInterval;
        }

        private void RecordRequestMetrics(PollResult result, DateTimeOffset now)
        {
            RecordRequestMetrics(result.Requests, now);
            RecordRequestMetrics(result.AuxiliaryRequests, now);
        }

        private void RecordRequestMetrics(
            IReadOnlyList<PollRequestResult> requests,
            DateTimeOffset now)
        {
            if (requests == null)
            {
                return;
            }

            foreach (var request in requests)
            {
                var endpoint = request.Endpoint.ToString();
                var resultLabel = request.Success ? "success" : "failure";

                _requestDurationMetric.WithLabels(endpoint, resultLabel).Observe(request.Duration.TotalSeconds);

                if (request.Success || request.ApiResponseSuccess)
                {
                    _lastSuccessTimestampMetric
                        .WithLabels(endpoint)
                        .Set(ToUnixSeconds(request.CompletedAt ?? now));
                }

                if (!request.Success)
                {
                    _requestFailuresMetric
                        .WithLabels(endpoint, ToFailureReasonLabel(request.FailureReason))
                        .Inc();
                }
            }
        }

        private void LogAuxiliaryResults(PollResult result, DateTimeOffset now)
        {
            var auxiliaryRequests = result.AuxiliaryRequests;

            if (auxiliaryRequests == null)
            {
                return;
            }

            foreach (var request in auxiliaryRequests)
            {
                if (request.Endpoint != CcuEndpoint.ProfilesInitial)
                {
                    continue;
                }

                if (request.Success)
                {
                    if (_profileFailureActive)
                    {
                        var failureDurationSeconds = _profileFailureSince.HasValue
                            ? Math.Max(0d, (now - _profileFailureSince.Value).TotalSeconds)
                            : 0d;

                        _logger.LogInformation(
                            ProfilesRecoveryMessageTemplate,
                            request.Endpoint.ToString(),
                            _profileFailures,
                            failureDurationSeconds);

                        _profileFailureActive = false;
                        _profileFailures = 0;
                        _profileFailureSince = null;
                    }
                }
                else
                {
                    _profileFailures++;

                    if (!_profileFailureActive)
                    {
                        _profileFailureActive = true;
                        _profileFailureSince = now;
                    }

                    var expectedFailure = IsExpectedFailure(request);

                    if (_profileFailures == 1)
                    {
                        _logger.LogWarning(
                            request.Exception,
                            ProfilesFailureMessageTemplate,
                            request.Endpoint.ToString(),
                            request.FailureReason?.ToString(),
                            _profileFailures,
                            request.HttpStatusCode?.ToString(),
                            request.CcuStatusCode?.ToString(),
                            request.StatusDescription);
                    }
                    else if (!expectedFailure)
                    {
                        _logger.LogError(
                            request.Exception,
                            ProfilesFailureMessageTemplate,
                            request.Endpoint.ToString(),
                            request.FailureReason?.ToString(),
                            _profileFailures,
                            request.HttpStatusCode?.ToString(),
                            request.CcuStatusCode?.ToString(),
                            request.StatusDescription);
                    }
                    else
                    {
                        _logger.LogDebug(
                            request.Exception,
                            ProfilesFailureMessageTemplate,
                            request.Endpoint.ToString(),
                            request.FailureReason?.ToString(),
                            _profileFailures,
                            request.HttpStatusCode?.ToString(),
                            request.CcuStatusCode?.ToString(),
                            request.StatusDescription);
                    }
                }
            }
        }

        private void UpdateStateMetrics(ConnectionState state)
        {
            foreach (var candidate in ConnectionStates)
            {
                _connectionStateMetric
                    .WithLabels(ToStateLabel(candidate))
                    .Set(candidate == state ? 1 : 0);
            }

            _consecutiveFailuresMetric.Set(_consecutiveFailures);
            _pollIntervalMetric.Set(_pollInterval.TotalSeconds);
        }

        private TimeSpan CalculateBackoffInterval(int consecutiveFailures)
        {
            var seconds = _basePollInterval.TotalSeconds * Math.Pow(2, consecutiveFailures);
            var maxSeconds = _maxPollInterval.TotalSeconds;

            if (seconds > maxSeconds)
            {
                seconds = maxSeconds;
            }

            return TimeSpan.FromSeconds(seconds);
        }

        private static bool AllRequestsSucceeded(IReadOnlyList<PollRequestResult> requests)
        {
            if (requests == null)
            {
                return true;
            }

            for (var i = 0; i < requests.Count; i++)
            {
                if (!requests[i].Success)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool HasAnySuccessfulRequest(IReadOnlyList<PollRequestResult> requests)
        {
            if (requests == null)
            {
                return false;
            }

            for (var i = 0; i < requests.Count; i++)
            {
                if (requests[i].Success)
                {
                    return true;
                }
            }

            return false;
        }

        private static string ToCycleResultLabel(bool allSucceeded, bool anySucceeded)
        {
            if (allSucceeded)
            {
                return "success";
            }

            return anySucceeded ? "partial" : "failure";
        }

        private static bool IsExpectedFailure(PollRequestResult failedRequest)
        {
            if (failedRequest == null)
            {
                return false;
            }

            return failedRequest.FailureReason is PollFailureReason.Timeout
                or PollFailureReason.Network
                or PollFailureReason.HttpStatus
                or PollFailureReason.StatusCode;
        }

        private static string ToFailureReasonLabel(PollFailureReason? reason)
        {
            return reason switch
            {
                PollFailureReason.Timeout => "timeout",
                PollFailureReason.Network => "network",
                PollFailureReason.HttpStatus => "http_status",
                PollFailureReason.StatusCode => "status_code",
                PollFailureReason.Deserialization => "deserialization",
                _ => "unexpected"
            };
        }

        private static string ToStateLabel(ConnectionState state)
        {
            return state switch
            {
                ConnectionState.Online => "online",
                ConnectionState.Degraded => "degraded",
                ConnectionState.Unavailable => "unavailable",
                _ => "unknown"
            };
        }

        private static double ToUnixSeconds(DateTimeOffset time)
        {
            return time.ToUnixTimeMilliseconds() / 1000d;
        }
    }
}
