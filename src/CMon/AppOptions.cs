namespace CMon
{
    public class AppOptions
    {
        public int CacheMinutes { get; set; } = 60;
        
        public int PollSeconds { get; set; } = 15;

        public int MaxPollIntervalSeconds { get; set; } = 60;

        public int HttpTimeoutSeconds { get; set; } = 30;

        public int ProfileRetrySeconds { get; set; } = 120;

        public int ConnectionLossWarningMinutes { get; set; } = 180;
        
        public string BaseUrl { get; set; } = "https://ccu.su/data.cgx";
        
        public string Imei { get; set; }

        public string Username { get; set; }

        public string Password { get; set; }
    }
}