using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CMon.Models.Ccu;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Prometheus.Client;

namespace CMon.Services
{
    public interface IDevicePoller
    {
        Task<PollResult> Poll(CancellationToken cancellationToken);
    }

    public class DefaultDevicePoller : IDevicePoller
    {
        public const string ProfilesInitialCacheKey = nameof(ProfilesInitial);
        public const string ProfilesInitialNextAttemptCacheKey = nameof(ProfilesInitial) + ".NextAttempt";

        private readonly ILogger<DefaultDevicePoller> _logger;
        private readonly IMemoryCache _memoryCache;
        private readonly ICcuGateway _gateway;
        private readonly IMetricFactory _metricFactory;
        private readonly AppOptions _settings;
        private readonly CcuEventLogger _eventLogger;

        public DefaultDevicePoller(
            ILogger<DefaultDevicePoller> logger,
            IOptions<AppOptions> settings,
            IMemoryCache memoryCache,
            ICcuGateway gateway,
            IMetricFactory metricFactory,
            CcuEventLogger eventLogger)
        {
            _logger = logger;
            _memoryCache = memoryCache;
            _gateway = gateway;
            _metricFactory = metricFactory;
            _settings = settings.Value;
            _eventLogger = eventLogger;
        }

        public async Task<PollResult> Poll(CancellationToken cancellationToken)
        {
            var auth = new Auth
            {
                Imei = _settings.Imei,
                Username = _settings.Username,
                Password = _settings.Password
            };

            var mainRequests = new List<PollRequestResult>();
            var auxiliaryRequests = new List<PollRequestResult>();
            var initial = _memoryCache.Get<ProfilesInitialResult>(ProfilesInitialCacheKey);

            try
            {
                var stateAndEventsExecution = await ExecuteRequestAsync(
                    CcuEndpoint.StateAndEvents,
                    ct => _gateway.GetStateAndEvents(auth, ct),
                    cancellationToken);

                mainRequests.Add(stateAndEventsExecution.Result);

                if (!stateAndEventsExecution.Result.Success)
                {
                    return PollResult.Failed(mainRequests, auxiliaryRequests);
                }

                try
                {
                    ApplyStateAndEvents(stateAndEventsExecution.Value, initial);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return PollResult.Cancelled(mainRequests, auxiliaryRequests);
                }
                catch (Exception ex)
                {
                    mainRequests[mainRequests.Count - 1] = ToProcessingFailure(stateAndEventsExecution.Result, ex);

                    return PollResult.Failed(mainRequests, auxiliaryRequests);
                }

                var controlPollExecution = await ExecuteRequestAsync(
                    CcuEndpoint.ControlPoll,
                    ct => _gateway.GetControlPoll(auth, ct),
                    cancellationToken);

                mainRequests.Add(controlPollExecution.Result);
                var controlPollSucceeded = controlPollExecution.Result.Success;

                if (controlPollSucceeded)
                {
                    try
                    {
                        ApplyControlPoll(controlPollExecution.Value);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return PollResult.Cancelled(mainRequests, auxiliaryRequests);
                    }
                    catch (Exception ex)
                    {
                        mainRequests[mainRequests.Count - 1] = ToProcessingFailure(controlPollExecution.Result, ex);
                        controlPollSucceeded = false;
                    }
                }

                if (!_memoryCache.TryGetValue(ProfilesInitialNextAttemptCacheKey, out _))
                {
                    var profilesExecution = await ExecuteRequestAsync(
                        CcuEndpoint.ProfilesInitial,
                        ct => _gateway.GetProfilesInitial(auth, ct),
                        cancellationToken);

                    auxiliaryRequests.Add(profilesExecution.Result);

                    if (profilesExecution.Result.Success)
                    {
                        _memoryCache.Set(ProfilesInitialCacheKey, profilesExecution.Value);
                        _memoryCache.Set(
                            ProfilesInitialNextAttemptCacheKey,
                            true,
                            TimeSpan.FromMinutes(Math.Max(1, _settings.CacheMinutes)));
                    }
                    else
                    {
                        _memoryCache.Set(
                            ProfilesInitialNextAttemptCacheKey,
                            true,
                            TimeSpan.FromSeconds(Math.Max(1, _settings.ProfileRetrySeconds)));
                    }
                }

                return controlPollSucceeded
                    ? PollResult.Success(mainRequests, auxiliaryRequests)
                    : PollResult.Partial(mainRequests, auxiliaryRequests);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return PollResult.Cancelled(mainRequests, auxiliaryRequests);
            }
        }

        private void ApplyControlPoll(ControlPollResult controlPoll)
        {
            if (controlPoll?.Status?.Code == StatusCode.Ok)
            {
                _metricFactory.CreateGauge("ccu_modem_status", string.Empty).Set(controlPoll.ControlPoll.ModemStatus);
                _metricFactory.CreateGauge("ccu_signal_dbm", string.Empty).Set(controlPoll.ControlPoll.Signal.dBm);
                _metricFactory.CreateGauge("ccu_signal_percent", string.Empty).Set(controlPoll.ControlPoll.Signal.Percent);
                _metricFactory.CreateGauge("ccu_signal_strength", string.Empty).Set(controlPoll.ControlPoll.Signal.Strength);
            }
        }

        private void ApplyStateAndEvents(StateAndEventsResult stateAndEvents, ProfilesInitialResult initial)
        {
            if (stateAndEvents?.Status?.Code == StatusCode.Ok)
            {
                _eventLogger.LogEvents(stateAndEvents.Events);

                if (double.TryParse(stateAndEvents.Power, CultureInfo.InvariantCulture, out var power))
                {
                    _metricFactory.CreateGauge("ccu_power_active", string.Empty).Set(1);
                    _metricFactory.CreateGauge("ccu_power_voltage", string.Empty).Set(power);
                }
                else
                {
                    _metricFactory.CreateGauge("ccu_power_active", string.Empty).Set(0);
                }
                
                if (double.TryParse(stateAndEvents.Balance, CultureInfo.InvariantCulture, out var balance))
                {
                    _metricFactory.CreateGauge("ccu_balance", string.Empty).Set(balance);     
                }
                
                _metricFactory.CreateGauge("ccu_temp", string.Empty).Set(stateAndEvents.Temp);
                _metricFactory.CreateGauge("ccu_case", string.Empty).Set(stateAndEvents.Case);
                _metricFactory.CreateGauge("ccu_battery_charge", string.Empty).Set(stateAndEvents.Battery.Charge ?? 0);
                _metricFactory.CreateGauge("ccu_battery_state", string.Empty).Set((int)stateAndEvents.Battery.State);
                
                var inputSchema = initial?.InputsSchema;
                var profileInputs = initial?.ProfilesInitial?.Inputs;

                for (var i = 0; i < stateAndEvents.Inputs.Length; i++)
                {
                    var input = stateAndEvents.Inputs[i];
                    
                    var num = i + 1;
                    var name = inputSchema != null && i < inputSchema.Length ? inputSchema[i] : null;
                    var profileInput = profileInputs != null && i < profileInputs.Length ? profileInputs[i] : null;
                    var type = profileInput != null ? (InputType?)profileInput.InputType : null;
                    
                    ConvertInputDiscrete(type, input.Voltage, out decimal voltage, out var temp);

                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(
                            "CCU input {InputNumber} ({InputType}) {InputName}: discrete {Discrete}, voltage {Voltage}, temperature {Temperature}",
                            num,
                            type,
                            name,
                            input.Voltage,
                            voltage,
                            temp);
                    }
                    
                    _metricFactory.CreateGauge($"ccu_in{num}_active", name).Set(input.Active);
                    _metricFactory.CreateGauge($"ccu_in{num}_discrete", name).Set(input.Voltage);
                    _metricFactory.CreateGauge($"ccu_in{num}_voltage", name).Set((double)voltage);
                    
                    if (temp.HasValue)
                    {
                        _metricFactory.CreateGauge($"ccu_in{num}_temp", name).Set((double)temp);
                    }
                    else
                    {
                        _metricFactory.Release($"ccu_in{num}_temp");
                    }
                }

                var outputSchema = initial?.OutputsSchema;

                for (var i = 0; i < stateAndEvents.Outputs.Length; i++)
                {
                    var output = stateAndEvents.Outputs[i];
                    
                    var num = i + 1;
                    var name = outputSchema != null && i < outputSchema.Length ? outputSchema[i] : null;
                    
                    _metricFactory.CreateGauge($"ccu_out{num}_active", name).Set(output);
                }
            }
        }

        private static PollRequestResult ToProcessingFailure(PollRequestResult result, Exception exception)
        {
            return new PollRequestResult
            {
                Endpoint = result.Endpoint,
                Success = false,
                ApiResponseSuccess = result.Success || result.ApiResponseSuccess,
                Duration = result.Duration,
                CompletedAt = result.CompletedAt,
                FailureReason = PollFailureReason.Unexpected,
                Exception = exception,
                HttpStatusCode = result.HttpStatusCode,
                CcuStatusCode = result.CcuStatusCode,
                StatusDescription = result.StatusDescription
            };
        }

        private static async Task<(T Value, PollRequestResult Result)> ExecuteRequestAsync<T>(
            CcuEndpoint endpoint,
            Func<CancellationToken, Task<T>> action,
            CancellationToken cancellationToken) where T : CommandResult
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                var value = await action(cancellationToken);
                stopwatch.Stop();
                var completedAt = DateTimeOffset.UtcNow;

                return (value, ValidateResult(endpoint, value, stopwatch.Elapsed, completedAt));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();

                return (default, CreateFailure(
                    endpoint,
                    stopwatch.Elapsed,
                    DateTimeOffset.UtcNow,
                    ClassifyFailure(ex),
                    ex));
            }
        }

        private static PollRequestResult ValidateResult<T>(
            CcuEndpoint endpoint,
            T value,
            TimeSpan duration,
            DateTimeOffset completedAt) where T : CommandResult
        {
            if (value == null)
            {
                return CreateFailure(
                    endpoint,
                    duration,
                    completedAt,
                    PollFailureReason.Unexpected,
                    new InvalidOperationException("CCU API returned no result."));
            }

            if (value.HttpStatusCode != HttpStatusCode.OK)
            {
                return CreateFailure(
                    endpoint,
                    duration,
                    completedAt,
                    PollFailureReason.HttpStatus,
                    null,
                    value.HttpStatusCode,
                    value.Status?.Code,
                    value.Status?.Description);
            }

            if (value.Status?.Code != StatusCode.Ok)
            {
                return CreateFailure(
                    endpoint,
                    duration,
                    completedAt,
                    PollFailureReason.StatusCode,
                    null,
                    value.HttpStatusCode,
                    value.Status?.Code,
                    value.Status?.Description);
            }

            return new PollRequestResult
            {
                Endpoint = endpoint,
                Success = true,
                ApiResponseSuccess = true,
                Duration = duration,
                CompletedAt = completedAt,
                HttpStatusCode = value.HttpStatusCode,
                CcuStatusCode = value.Status?.Code
            };
        }

        private static PollRequestResult CreateFailure(
            CcuEndpoint endpoint,
            TimeSpan duration,
            DateTimeOffset completedAt,
            PollFailureReason reason,
            Exception exception,
            HttpStatusCode? httpStatusCode = null,
            StatusCode? ccuStatusCode = null,
            string statusDescription = null)
        {
            return new PollRequestResult
            {
                Endpoint = endpoint,
                Success = false,
                Duration = duration,
                CompletedAt = completedAt,
                FailureReason = reason,
                Exception = exception,
                HttpStatusCode = httpStatusCode,
                CcuStatusCode = ccuStatusCode,
                StatusDescription = statusDescription
            };
        }

        private static PollFailureReason ClassifyFailure(Exception exception)
        {
            if (exception is TimeoutException
                || exception is OperationCanceledException
                || exception.InnerException is TimeoutException
                || exception.InnerException is OperationCanceledException)
            {
                return PollFailureReason.Timeout;
            }

            if (exception is HttpRequestException
                || exception is IOException
                || exception is SocketException)
            {
                return PollFailureReason.Network;
            }

            if (exception is JsonException)
            {
                return PollFailureReason.Deserialization;
            }

            return PollFailureReason.Unexpected;
        }
        
        private static void ConvertInputDiscrete(InputType? inputType, long discrete, out decimal voltage, out decimal? temp)
        {
            const decimal maxRangeVal = 4095;
            
            voltage = discrete * 10M / maxRangeVal;
            temp = null;

            if (inputType == InputType.Rtd02)
            {
                temp = (voltage / 3M - 0.5M) / 0.01M;
            }
            else if (inputType == InputType.Rtd03)
            {
                temp = (voltage / 5M - 0.5M) / 0.01M;
            }
            else if (inputType == InputType.Rtd04)
            {
                temp = -3.03641M * (decimal)Math.Pow((double)voltage, 3) 
                    + 25.5916M * (decimal)Math.Pow((double)voltage, 2) 
                    - 87.9556M * voltage + 120.641M;

                // wrong convert for output temp
                // temp = -40.3289M * (decimal)Math.Log(0.28738 * (double)voltage);
            }
        }
    }
}
