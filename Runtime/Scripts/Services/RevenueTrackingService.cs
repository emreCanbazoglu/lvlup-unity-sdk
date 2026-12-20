using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;
using LvlUp.Models;
using LvlUp.Utils;

namespace LvlUp.Services
{
    /// <summary>
    /// Service responsible for tracking revenue (ads and IAP)
    /// Handles revenue queueing, batching, flushing, and offline persistence
    /// </summary>
    public class RevenueTrackingService
    {
        private readonly LvlUpHttpClient _httpClient;
        private readonly LvlUpConfig _config;
        private readonly MonoBehaviour _coroutineRunner;
        private readonly Func<string> _getUserId;
        private readonly Func<string> _getSessionId;
        private readonly Func<int> _getSessionNum;
        private readonly Func<Dictionary<string, string>> _getAbTests;
        private readonly Func<GeoData> _getGeoData;
        private readonly Func<string> _getPlatform;
        private readonly Func<string> _getManufacturer;

        private string _deviceId;
        private string _appVersion;
        private string _appBuild;

        // Revenue queue for offline support
        private List<RevenueData> _revenueBatch = new List<RevenueData>();
        private List<RevenueData> _inFlightBatch = null;
        private bool _hasLoadedPersistedRevenue = false;
        private bool _isSendingRevenue = false;
        // A flush asked for while a send was running; served as soon as that send succeeds.
        private bool _flushAfterCurrentSend = false;

        // Test seam: replaces the HTTP send. Receives the batch and a completion callback (true = server has it).
        internal Action<List<RevenueData>, Action<bool>> SendBatchOverride;

        // PlayerPrefs keys for persistence
        private const string PREF_OFFLINE_REVENUE = "LvlUp_OfflineRevenue";
        private const string PREF_OFFLINE_REVENUE_COUNT = "LvlUp_OfflineRevenueCount";

        private const int MAX_REVENUE_QUEUE_HARD_CAP = 500; // Hard cap for queued revenue items

        // Transaction deduplication — prevents double-tracking when both
        // TrackPurchase() and manual TrackInAppPurchase() are called for the same purchase.
        private readonly HashSet<string> _recentTransactionIds = new HashSet<string>();
        private const int MAX_DEDUP_ENTRIES = 200;

        public RevenueTrackingService(
            LvlUpHttpClient httpClient,
            LvlUpConfig config,
            MonoBehaviour coroutineRunner,
            Func<string> getUserId,
            Func<string> getSessionId,
            Func<int> getSessionNum,
            Func<Dictionary<string, string>> getAbTests,
            Func<GeoData> getGeoData,
            Func<string> getPlatform,
            Func<string> getManufacturer)
        {
            _httpClient = httpClient;
            _config = config;
            _coroutineRunner = coroutineRunner;
            _getUserId = getUserId;
            _getSessionId = getSessionId;
            _getSessionNum = getSessionNum;
            _getAbTests = getAbTests;
            _getGeoData = getGeoData;
            _getPlatform = getPlatform;
            _getManufacturer = getManufacturer;
        }

        /// <summary>
        /// Initialize service - load persisted revenue
        /// </summary>
        public void Initialize()
        {
            LoadPersistedRevenue();
        }

        /// <summary>
        /// Track revenue (Ad Impression or In-App Purchase)
        /// </summary>
        public void TrackRevenue(RevenueData revenueData, Action<ApiResponse> callback = null)
        {
            if (revenueData == null)
            {
                Debug.LogError("[LvlUp] RevenueData cannot be null");
                callback?.Invoke(new ApiResponse { success = false, error = "RevenueData cannot be null" });
                return;
            }

            // Deduplicate IAP by transactionId — prevents double-tracking when both
            // TrackPurchase() and manual TrackInAppPurchase() are called for the same purchase.
            if (revenueData.revenueType == "IN_APP_PURCHASE" && !string.IsNullOrEmpty(revenueData.transactionId))
            {
                if (_recentTransactionIds.Contains(revenueData.transactionId))
                {
                    if (_config.enableDebugLogs)
                        Debug.Log($"[LvlUp] Duplicate IAP skipped (transactionId: {revenueData.transactionId})");
                    callback?.Invoke(new ApiResponse { success = true, message = "Duplicate skipped" });
                    return;
                }

                _recentTransactionIds.Add(revenueData.transactionId);

                // Evict half the entries when the set gets too large,
                // keeping roughly the most recent half to continue deduplication.
                if (_recentTransactionIds.Count > MAX_DEDUP_ENTRIES)
                {
                    int removeCount = _recentTransactionIds.Count / 2;
                    var enumerator = _recentTransactionIds.GetEnumerator();
                    var toRemove = new List<string>(removeCount);
                    while (enumerator.MoveNext() && toRemove.Count < removeCount)
                    {
                        toRemove.Add(enumerator.Current);
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        _recentTransactionIds.Remove(toRemove[i]);
                    }
                }
            }

            // Consume the pending placement only for purchases that are actually queued.
            if (revenueData.revenueType == "IN_APP_PURCHASE")
                revenueData.iapPlacement = PurchasePlacementContext.Shared.Resolve(revenueData.productId, revenueData.iapPlacement);

            // A batch in flight when the app is paused is also persisted, and the copy is resent on the next
            // launch if the app is killed before the response arrives. The ID lets the backend drop that resend.
            if (revenueData.revenueType == "AD_IMPRESSION" && string.IsNullOrEmpty(revenueData.adImpressionId))
                revenueData.adImpressionId = Guid.NewGuid().ToString("N");

            // Populate context from current session and metadata
            PopulateRevenueContext(revenueData);

            LvlUpEventMonitor.Report(LvlUpTrackedKind.Revenue, revenueData.revenueType, revenueData);

            // Add to batch
            _revenueBatch.Add(revenueData);
            EnforceRevenueQueueCap();

            // Written as soon as it is queued, not only on pause, so a crash or kill keeps it for the next launch.
            PersistRevenue();

            if (_config.enableDebugLogs)
            {
                string type = revenueData.revenueType == "AD_IMPRESSION" ? "Ad" : "IAP";
                Debug.Log($"[LvlUp] Revenue queued: {type} ${revenueData.revenue:F4} (Batch: {_revenueBatch.Count})");
            }

            // Ad impressions go out at once: players often close the app right after an ad, and an
            // impression still waiting for the flush interval then arrives only if they come back.
            bool sendNow = revenueData.revenueType == "AD_IMPRESSION" && _config.sendAdImpressionsImmediately;
            if (sendNow || _revenueBatch.Count >= _config.eventBatchSize)
            {
                FlushRevenueQueue();
            }

            callback?.Invoke(new ApiResponse { success = true, message = "Revenue queued" });
        }

        /// <summary>
        /// Track an ad impression (convenience method)
        /// </summary>
        public void TrackAdImpression(string adNetworkName, string adFormat, double revenue,
            string adUnitId = null, string placement = null, string creativeId = null)
        {
            string resolvedPlacement = AdPlacementContext.Shared.Resolve(adFormat, placement);
            TrackResolvedAdImpression(adNetworkName, adFormat, revenue, adUnitId, resolvedPlacement, creativeId,
                null, 0);
        }

        // The ad-network service has already resolved and consumed custom placement state.
        internal void TrackResolvedAdImpression(string adNetworkName, string adFormat, double revenue,
            string adUnitId, string placement, string creativeId, string adImpressionId, long timestamp)
        {
            TrackRevenue(CreateAdImpression(adNetworkName, adFormat, revenue, adUnitId, placement, creativeId,
                adImpressionId, timestamp));
        }

        /// <summary>
        /// Track an in-app purchase (convenience method)
        /// </summary>
        public void TrackInAppPurchase(string productId, double revenue, string currency, double revenueUSD, string transactionId,
            string store = null, string productName = null, string productType = null, int quantity = 1, bool isVerified = false,
            string placement = null)
        {
            var revenueData = new RevenueData
            {
                revenueType = "IN_APP_PURCHASE",
                revenue = revenue,
                currency = currency,
                revenueUSD = revenueUSD,
                productId = productId,
                productName = productName,
                productType = productType,
                transactionId = transactionId,
                store = store,
                quantity = quantity,
                isVerified = isVerified,
                iapPlacement = placement
            };

            TrackRevenue(revenueData);
        }

        /// <summary>
        /// Flush the revenue queue and send to server
        /// </summary>
        public void FlushRevenueQueue()
        {
            if (_revenueBatch.Count == 0)
                return;

            if (_isSendingRevenue)
            {
                _flushAfterCurrentSend = true;
                return;
            }

            if (SendBatchOverride == null && (_coroutineRunner == null || _httpClient == null))
                return;

            _isSendingRevenue = true;
            _flushAfterCurrentSend = false;

            _inFlightBatch = new List<RevenueData>(_revenueBatch);
            _revenueBatch.Clear();

            if (_config.enableDebugLogs)
                Debug.Log($"[LvlUp] Flushing revenue batch: {_inFlightBatch.Count} items");

            var batch = _inFlightBatch;
            if (SendBatchOverride != null)
                SendBatchOverride(batch, success => OnRevenueBatchSent(batch, success));
            else
                _coroutineRunner.StartCoroutine(SendRevenueBatch(batch));
        }

        /// <summary>
        /// Get the number of queued revenue items
        /// </summary>
        public int GetQueuedRevenueCount()
        {
            return _revenueBatch.Count;
        }

        /// <summary>
        /// Persist revenue (Ad Impression or In-App Purchase) for offline support with guards
        /// </summary>
        public void PersistRevenue(List<RevenueData> revenue)
        {
            if (!_config.persistQueueToDisk)
                return;

            if (revenue == null || revenue.Count == 0)
            {
                ClearPersistedRevenue();
                return;
            }

            try
            {
                int maxQueueSize = GetMaxRevenueQueueSize();
                int itemsToStore = Mathf.Min(revenue.Count, maxQueueSize);
                if (itemsToStore < revenue.Count)
                {
                    Debug.LogWarning($"[LvlUp] Limiting persisted revenue from {revenue.Count} to {itemsToStore} to keep queue bounded");
                }

                int startIndex = Mathf.Max(0, revenue.Count - itemsToStore);
                int previousCount = PlayerPrefs.GetInt(PREF_OFFLINE_REVENUE_COUNT, 0);

                for (int i = 0; i < itemsToStore; i++)
                {
                    // JsonUtility omits Dictionary and nullable fields, including abTests and currentLevelOrder.
                    string json = JsonConvert.SerializeObject(revenue[startIndex + i]);
                    string key = $"{PREF_OFFLINE_REVENUE}_{i}";
                    PlayerPrefs.SetString(key, json);
                }

                PlayerPrefs.SetInt(PREF_OFFLINE_REVENUE_COUNT, itemsToStore);
                DeleteIndexedPrefRange(PREF_OFFLINE_REVENUE, itemsToStore, previousCount);
                PlayerPrefs.Save();

                if (_config.enableDebugLogs)
                    Debug.Log($"[LvlUp] Persisted {itemsToStore} revenue items for offline");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[LvlUp] Failed to persist revenue: {ex.Message}");
            }
        }

        /// <summary>
        /// Persist all pending revenue (queued + in-flight) for offline support.
        /// Called from OnApplicationPause and OnApplicationQuit to ensure no data
        /// is lost when the app goes to background or is terminated.
        /// When nothing is pending, clears any stale persisted data.
        /// </summary>
        public void PersistRevenue()
        {
            if (!_config.persistQueueToDisk)
                return;

            EnforceRevenueQueueCap();

            // Combine in-flight items (being sent) with queued items so nothing
            // is lost if the app is killed before the send coroutine completes.
            var toPersist = new List<RevenueData>();

            if (_inFlightBatch != null && _inFlightBatch.Count > 0)
                toPersist.AddRange(_inFlightBatch);

            if (_revenueBatch.Count > 0)
                toPersist.AddRange(_revenueBatch);

            if (toPersist.Count > 0)
            {
                PersistRevenue(toPersist);
            }
            else
            {
                // Nothing pending — clear any stale persisted data left over from
                // a previous session or a send that succeeded without clearing.
                ClearPersistedRevenue();
            }
        }

        /// <summary>
        /// Clear all persisted offline revenue.
        /// Always attempts cleanup regardless of persistQueueToDisk setting,
        /// so data from a previous config is never orphaned.
        /// </summary>
        private void ClearPersistedRevenue()
        {
            try
            {
                int count = PlayerPrefs.GetInt(PREF_OFFLINE_REVENUE_COUNT, 0);
                if (count <= 0)
                {
                    // Count key might already be gone; nothing to do.
                    PlayerPrefs.DeleteKey(PREF_OFFLINE_REVENUE_COUNT);
                    return;
                }

                // Safety cap: never loop more than the hard cap to avoid runaway
                // iteration if the count value is corrupted.
                int safeCap = Mathf.Min(count, MAX_REVENUE_QUEUE_HARD_CAP);
                DeleteIndexedPrefRange(PREF_OFFLINE_REVENUE, 0, safeCap);

                // Delete count key
                PlayerPrefs.DeleteKey(PREF_OFFLINE_REVENUE_COUNT);
                PlayerPrefs.Save();

                if (_config.enableDebugLogs && count > 0)
                    Debug.Log($"[LvlUp] Cleared {safeCap} persisted offline revenue items");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[LvlUp] Failed to clear persisted revenue: {ex.Message}");
            }
        }

        /// <summary>
        /// Sync persisted state to match actual pending items after a send completes.
        /// Ensures PlayerPrefs always reflects the true pending state — no stale data.
        /// </summary>
        private void SyncPersistedState()
        {
            if (!_config.persistQueueToDisk)
                return;

            if (_revenueBatch.Count > 0)
            {
                PersistRevenue(_revenueBatch);
            }
            else
            {
                ClearPersistedRevenue();
            }
        }

        /// <summary>
        /// Reads the fields every revenue item carries. Main thread only: it reads Unity's device and app info.
        /// </summary>
        internal RevenueContext CaptureContext()
        {
            if (_deviceId == null)
            {
                _deviceId = SystemInfo.deviceUniqueIdentifier;
                _appVersion = Application.version;
                _appBuild = DeviceInfo.GetAppBuild();
            }

            var geoData = _getGeoData();
            string countryCode = _config.enableGeoTracking && geoData != null ? geoData.countryCode : null;

            return new RevenueContext(_getUserId(), _getSessionId(), _getPlatform(), _deviceId, _appVersion,
                _appBuild, countryCode, _getAbTests?.Invoke());
        }

        internal static RevenueData CreateAdImpression(string adNetworkName, string adFormat, double revenue,
            string adUnitId, string placement, string creativeId, string adImpressionId, long timestamp)
        {
            var revenueData = new RevenueData
            {
                revenueType = "AD_IMPRESSION",
                revenue = revenue,
                currency = "USD",
                adNetworkName = adNetworkName,
                adFormat = adFormat,
                adUnitId = adUnitId,
                adPlacement = placement,
                adCreativeId = creativeId,
                adImpressionId = adImpressionId
            };

            if (timestamp > 0)
                revenueData.timestamp = timestamp;

            return revenueData;
        }

        private void PopulateRevenueContext(RevenueData revenueData)
        {
            CaptureContext().Apply(revenueData);

            // Auto-inject current level order for IAP events only (ARPU-by-level).
            // Skipped for ad impressions — impression cadence is not player-driven, so
            // attributing each impression to the player's current level adds noise, not
            // signal. If the caller already set currentLevelOrder explicitly, keep it.
            if (revenueData.revenueType == "IN_APP_PURCHASE" && !revenueData.currentLevelOrder.HasValue)
            {
                revenueData.currentLevelOrder = _config.currentLevelOrder;
            }
        }

        private IEnumerator SendRevenueBatch(List<RevenueData> batch)
        {
            var request = new
            {
                userId = _getUserId(),
                sessionId = _getSessionId(),
                revenueData = batch
            };

            bool requestComplete = false;
            bool requestSuccess = false;

            yield return _httpClient.Post<object>("analytics/revenue", request, response =>
            {
                requestComplete = true;
                requestSuccess = response.success;

                if (response.success)
                {
                    if (_config.enableDebugLogs)
                        Debug.Log($"[LvlUp] Revenue batch sent successfully: {batch.Count} items");
                }
                else
                {
                    Debug.LogWarning($"[LvlUp] Failed to send revenue batch: {response.error}");
                }
            });

            yield return new WaitUntil(() => requestComplete);

            OnRevenueBatchSent(batch, requestSuccess);
        }

        private void OnRevenueBatchSent(List<RevenueData> batch, bool success)
        {
            if (!success)
            {
                // Re-queue failed items for retry
                _revenueBatch.InsertRange(0, batch);
                EnforceRevenueQueueCap();
            }

            _inFlightBatch = null;
            _isSendingRevenue = false;

            // After every send (success or failure), sync persisted state so
            // PlayerPrefs always matches actual pending items. On success this
            // clears stale data; on failure this persists the re-queued items.
            SyncPersistedState();

            // Revenue tracked during a successful send goes out now. After a failure it waits for the
            // flush interval or the next impression, so an offline device does not retry in a loop.
            bool flushRequested = _flushAfterCurrentSend;
            _flushAfterCurrentSend = false;

            if (_revenueBatch.Count >= _config.eventBatchSize || (success && flushRequested))
            {
                FlushRevenueQueue();
            }
        }

        private void LoadPersistedRevenue()
        {
            if (_hasLoadedPersistedRevenue)
                return;

            _hasLoadedPersistedRevenue = true;

            try
            {
                int count = PlayerPrefs.GetInt(PREF_OFFLINE_REVENUE_COUNT, 0);
                if (count == 0)
                {
                    // Sweep for any orphaned keys left by a previous crash or
                    // SDK version that didn't clean up properly.
                    SweepOrphanedKeys(0);
                    return;
                }

                // Safety check: if persisted count is suspiciously high, it might be corrupted
                if (count > GetMaxRevenueQueueSize() * 2)
                {
                    Debug.LogWarning($"[LvlUp] Persisted revenue count ({count}) exceeds safety threshold ({GetMaxRevenueQueueSize() * 2}). Data may be corrupted. Clearing.");
                    ClearPersistedRevenue();
                    SweepOrphanedKeys(0);
                    return;
                }

                int loadedCount = 0;
                int skippedCount = 0;

                for (int i = 0; i < count; i++)
                {
                    string key = $"{PREF_OFFLINE_REVENUE}_{i}";
                    if (PlayerPrefs.HasKey(key))
                    {
                        try
                        {
                            string json = PlayerPrefs.GetString(key);

                            // Sanity check: JSON string shouldn't be unreasonably large
                            if (json.Length > 100000) // 100KB per revenue item is unreasonable
                            {
                                Debug.LogWarning($"[LvlUp] Revenue {i} data suspiciously large ({json.Length} bytes). Skipping to prevent memory issues.");
                                skippedCount++;
                                PlayerPrefs.DeleteKey(key);
                                continue;
                            }

                            var revenue = JsonConvert.DeserializeObject<RevenueData>(json);
                            if (revenue != null)
                            {
                                _revenueBatch.Add(revenue);
                                loadedCount++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning($"[LvlUp] Failed to deserialize revenue {i}: {ex.Message}");
                            skippedCount++;
                        }

                        PlayerPrefs.DeleteKey(key);
                    }
                }

                PlayerPrefs.DeleteKey(PREF_OFFLINE_REVENUE_COUNT);

                // Sweep for orphaned keys beyond the count (from prior crashes/versions)
                SweepOrphanedKeys(count);

                PlayerPrefs.Save();

                if (loadedCount > 0 && _config.enableDebugLogs)
                    Debug.Log($"[LvlUp] Loaded {loadedCount} persisted offline revenue items" + (skippedCount > 0 ? $" (skipped {skippedCount} corrupted)" : ""));

                EnforceRevenueQueueCap();

                // Loaded revenue stays on disk until the server has it.
                if (loadedCount > 0)
                    PersistRevenue();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[LvlUp] Failed to load persisted revenue: {ex.Message}");
                // Clear potentially corrupted data
                try
                {
                    ClearPersistedRevenue();
                    SweepOrphanedKeys(0);
                }
                catch (Exception clearEx)
                {
                    Debug.LogWarning($"[LvlUp] Failed to clear corrupted revenue: {clearEx.Message}");
                }
            }
        }

        /// <summary>
        /// Delete any orphaned PlayerPrefs keys beyond startIndex up to the hard cap.
        /// Guards against keys left behind by a crash mid-persist or a previous
        /// SDK version that didn't clean up properly.
        /// </summary>
        private void SweepOrphanedKeys(int startIndex)
        {
            int swept = 0;
            for (int i = startIndex; i < MAX_REVENUE_QUEUE_HARD_CAP; i++)
            {
                string key = $"{PREF_OFFLINE_REVENUE}_{i}";
                if (PlayerPrefs.HasKey(key))
                {
                    PlayerPrefs.DeleteKey(key);
                    swept++;
                }
            }

            if (swept > 0)
            {
                PlayerPrefs.Save();
                if (_config.enableDebugLogs)
                    Debug.Log($"[LvlUp] Swept {swept} orphaned revenue keys from PlayerPrefs");
            }
        }

        private int GetMaxRevenueQueueSize()
        {
            return Mathf.Max(1, Mathf.Min(_config.maxQueueSize, MAX_REVENUE_QUEUE_HARD_CAP));
        }

        private void EnforceRevenueQueueCap()
        {
            int maxQueueSize = GetMaxRevenueQueueSize();
            if (_revenueBatch.Count <= maxQueueSize)
                return;

            int overflow = _revenueBatch.Count - maxQueueSize;
            _revenueBatch.RemoveRange(0, overflow);

            if (_config.enableDebugLogs)
                Debug.LogWarning($"[LvlUp] Revenue queue cap reached ({maxQueueSize}). Dropped {overflow} oldest revenue item(s).");
        }

        private void DeleteIndexedPrefRange(string prefix, int startInclusive, int endExclusive)
        {
            if (endExclusive <= startInclusive)
                return;

            for (int i = startInclusive; i < endExclusive; i++)
            {
                PlayerPrefs.DeleteKey($"{prefix}_{i}");
            }
        }
    }
}
