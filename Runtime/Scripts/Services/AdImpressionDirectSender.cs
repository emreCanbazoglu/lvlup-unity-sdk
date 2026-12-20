using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using LvlUp.Models;
using Newtonsoft.Json;

namespace LvlUp.Services
{
    /// <summary>
    /// Sends an ad impression from the thread that reports it, without waiting for Unity's player loop.
    /// MAX reports full-screen ad revenue while the ad is showing and the loop is paused; a send that waits for the
    /// loop starts only after the ad closes, and is lost when the player leaves the game from the ad.
    /// </summary>
    internal class AdImpressionDirectSender
    {
        private const string ENDPOINT = "analytics/revenue";

        private readonly Func<string, bool> _post;
        private readonly Action<Action> _runInBackground;
        private readonly ConcurrentQueue<RevenueData> _delivered = new ConcurrentQueue<RevenueData>();
        private volatile RevenueContext _context;

        internal AdImpressionDirectSender(LvlUpHttpClient httpClient)
            : this(json => httpClient.PostBlocking(ENDPOINT, json),
                work => ThreadPool.QueueUserWorkItem(_ => work()))
        {
        }

        internal AdImpressionDirectSender(Func<string, bool> post, Action<Action> runInBackground)
        {
            _post = post;
            _runInBackground = runInBackground;
        }

        internal void SetContext(RevenueContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Starts the send in the background. Returns false, having started nothing, until the main thread has
        /// supplied a context with a user.
        /// </summary>
        internal bool TrySend(PendingAdImpression impression, Action<bool> onCompleted)
        {
            var context = _context;
            if (context == null || string.IsNullOrEmpty(context.UserId))
                return false;

            var revenueData = RevenueTrackingService.CreateAdImpression(impression.adNetworkName,
                impression.adFormat, impression.revenue, impression.adUnitId, impression.placement,
                impression.creativeId, impression.adImpressionId, impression.timestamp);
            context.Apply(revenueData);

            _runInBackground(() =>
            {
                bool isSent = Send(context, revenueData);
                if (isSent)
                    _delivered.Enqueue(revenueData);
                onCompleted(isSent);
            });
            return true;
        }

        internal bool TryTakeDelivered(out RevenueData revenueData)
        {
            return _delivered.TryDequeue(out revenueData);
        }

        private bool Send(RevenueContext context, RevenueData revenueData)
        {
            try
            {
                string json = JsonConvert.SerializeObject(new
                {
                    userId = context.UserId,
                    sessionId = context.SessionId,
                    revenueData = new List<RevenueData> { revenueData }
                });
                return _post(json);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
