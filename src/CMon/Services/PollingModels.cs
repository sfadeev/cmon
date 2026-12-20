using System;
using System.Collections.Generic;
using System.Net;
using CMon.Models.Ccu;

namespace CMon.Services
{
    public enum CcuEndpoint
    {
        ProfilesInitial,
        ControlPoll,
        StateAndEvents
    }

    public enum PollOutcome
    {
        Success,
        Partial,
        Failed,
        Cancelled
    }

    public enum PollFailureReason
    {
        Timeout,
        Network,
        HttpStatus,
        StatusCode,
        Deserialization,
        Unexpected
    }

    public enum ConnectionState
    {
        Online,
        Degraded,
        Unavailable
    }

    public class PollRequestResult
    {
        public CcuEndpoint Endpoint { get; init; }

        public bool Success { get; init; }

        public bool ApiResponseSuccess { get; init; }

        public TimeSpan Duration { get; init; }

        public DateTimeOffset? CompletedAt { get; init; }

        public PollFailureReason? FailureReason { get; init; }

        public Exception Exception { get; init; }

        public HttpStatusCode? HttpStatusCode { get; init; }

        public StatusCode? CcuStatusCode { get; init; }

        public string StatusDescription { get; init; }
    }

    public class PollResult
    {
        public PollOutcome Outcome { get; init; }

        public IReadOnlyList<PollRequestResult> Requests { get; init; } = Array.Empty<PollRequestResult>();

        public IReadOnlyList<PollRequestResult> AuxiliaryRequests { get; init; } = Array.Empty<PollRequestResult>();

        public Exception Exception { get; init; }

        public bool HasSuccessfulResponse
        {
            get
            {
                for (var i = 0; i < Requests.Count; i++)
                {
                    if (Requests[i].Success || Requests[i].ApiResponseSuccess)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public PollRequestResult FailedRequest
        {
            get
            {
                for (var i = Requests.Count - 1; i >= 0; i--)
                {
                    if (!Requests[i].Success)
                    {
                        return Requests[i];
                    }
                }

                return null;
            }
        }

        public static PollResult Success(
            IReadOnlyList<PollRequestResult> requests,
            IReadOnlyList<PollRequestResult> auxiliaryRequests = null)
        {
            return new PollResult
            {
                Outcome = PollOutcome.Success,
                Requests = requests,
                AuxiliaryRequests = auxiliaryRequests ?? Array.Empty<PollRequestResult>()
            };
        }

        public static PollResult Partial(
            IReadOnlyList<PollRequestResult> requests,
            IReadOnlyList<PollRequestResult> auxiliaryRequests = null)
        {
            return new PollResult
            {
                Outcome = PollOutcome.Partial,
                Requests = requests,
                AuxiliaryRequests = auxiliaryRequests ?? Array.Empty<PollRequestResult>()
            };
        }

        public static PollResult Failed(
            IReadOnlyList<PollRequestResult> requests,
            IReadOnlyList<PollRequestResult> auxiliaryRequests = null)
        {
            return new PollResult
            {
                Outcome = PollOutcome.Failed,
                Requests = requests,
                AuxiliaryRequests = auxiliaryRequests ?? Array.Empty<PollRequestResult>()
            };
        }

        public static PollResult Unexpected(Exception exception)
        {
            return new PollResult { Outcome = PollOutcome.Failed, Exception = exception };
        }

        public static PollResult Cancelled(
            IReadOnlyList<PollRequestResult> requests,
            IReadOnlyList<PollRequestResult> auxiliaryRequests = null)
        {
            return new PollResult
            {
                Outcome = PollOutcome.Cancelled,
                Requests = requests,
                AuxiliaryRequests = auxiliaryRequests ?? Array.Empty<PollRequestResult>()
            };
        }
    }
}
