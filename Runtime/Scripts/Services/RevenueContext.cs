using System.Collections.Generic;
using LvlUp.Models;

namespace LvlUp.Services
{
    /// <summary>
    /// The player and device fields every revenue item carries, read on Unity's main thread. Immutable, so a copy
    /// taken there can be applied on any thread.
    /// </summary>
    internal sealed class RevenueContext
    {
        internal string UserId { get; }
        internal string SessionId { get; }
        private readonly string _platform;
        private readonly string _deviceId;
        private readonly string _appVersion;
        private readonly string _appBuild;
        private readonly string _countryCode;
        private readonly Dictionary<string, string> _abTests;

        internal RevenueContext(string userId, string sessionId, string platform, string deviceId,
            string appVersion, string appBuild, string countryCode, Dictionary<string, string> abTests)
        {
            UserId = userId;
            SessionId = sessionId;
            _platform = platform;
            _deviceId = deviceId;
            _appVersion = appVersion;
            _appBuild = appBuild;
            _countryCode = countryCode;
            _abTests = abTests != null && abTests.Count > 0 ? new Dictionary<string, string>(abTests) : null;
        }

        internal void Apply(RevenueData revenueData)
        {
            revenueData.platform = _platform;
            revenueData.deviceId = _deviceId;
            revenueData.appVersion = _appVersion;
            revenueData.appBuild = _appBuild;

            if (_countryCode != null)
                revenueData.countryCode = _countryCode;

            if (revenueData.abTests == null && _abTests != null)
                revenueData.abTests = new Dictionary<string, string>(_abTests);
        }
    }
}
