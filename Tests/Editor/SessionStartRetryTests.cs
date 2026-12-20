using System;
using System.Collections.Generic;
using LvlUp.Models;
using LvlUp.Services;
using NUnit.Framework;
using UnityEngine;

namespace LvlUp.Tests
{
    public class SessionStartRetryTests
    {
        private const string SessionNumberKey = "LvlUp_SessionNumber";
        private const string StartsKey = "LvlUp_PendingSessionStarts";
        private const string StartCountKey = "LvlUp_PendingSessionStartCount";
        private const string EndsKey = "LvlUp_PendingSessionEnds";
        private const string EndCountKey = "LvlUp_PendingSessionEndCount";
        private const int SavedSlots = 8;

        private class Runner : MonoBehaviour
        {
        }

        private Dictionary<string, int> _savedInts;
        private Dictionary<string, string> _savedStrings;
        private GameObject _runnerObject;
        private List<SessionStartRequest> _requests;
        private List<string> _sessionIds;
        private int _startedCount;
        private string _nextSessionId;

        [SetUp]
        public void SetUp()
        {
            _savedInts = new Dictionary<string, int>();
            foreach (string key in new[] { SessionNumberKey, StartCountKey, EndCountKey })
            {
                if (PlayerPrefs.HasKey(key)) _savedInts[key] = PlayerPrefs.GetInt(key);
                PlayerPrefs.DeleteKey(key);
            }

            _savedStrings = new Dictionary<string, string>();
            foreach (string key in SlotKeys())
            {
                if (PlayerPrefs.HasKey(key)) _savedStrings[key] = PlayerPrefs.GetString(key);
                PlayerPrefs.DeleteKey(key);
            }

            _runnerObject = new GameObject("SessionStartRetryTests");
            _requests = new List<SessionStartRequest>();
            _sessionIds = new List<string>();
            _startedCount = 0;
            _nextSessionId = null;
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(_runnerObject);

            foreach (string key in new[] { SessionNumberKey, StartCountKey, EndCountKey }) PlayerPrefs.DeleteKey(key);
            foreach (string key in SlotKeys()) PlayerPrefs.DeleteKey(key);
            foreach (var pair in _savedInts) PlayerPrefs.SetInt(pair.Key, pair.Value);
            foreach (var pair in _savedStrings) PlayerPrefs.SetString(pair.Key, pair.Value);
            PlayerPrefs.Save();
        }

        [Test]
        public void RetriedStartBecomesTheCurrentSession()
        {
            var service = CreateService();
            service.StartSession("user");
            Assert.IsNull(service.GetCurrentSession());

            _nextSessionId = "session_1";
            service.RetryPendingSessions();

            Assert.AreEqual("session_1", service.GetCurrentSession()?.sessionId);
            CollectionAssert.AreEqual(new[] { "session_1" }, _sessionIds);
            Assert.AreSame(_requests[0], _requests[1]);
        }

        [Test]
        public void RetriedStartIsNotReportedAsASecondSession()
        {
            var service = CreateService();
            service.StartSession("user");
            _nextSessionId = "session_1";
            service.RetryPendingSessions();

            Assert.AreEqual(1, _startedCount);
            Assert.AreEqual(1, service.GetSessionNumber());
        }

        [Test]
        public void FailedRetryLeavesNoSession()
        {
            var service = CreateService();
            service.StartSession("user");
            service.RetryPendingSessions();

            Assert.AreEqual(2, _requests.Count);
            Assert.IsNull(service.GetCurrentSession());
        }

        [Test]
        public void StartFromAnEarlierLaunchDoesNotBecomeTheCurrentSession()
        {
            CreateService().StartSession("user");

            var service = CreateService();
            service.Initialize();
            _nextSessionId = "earlier_launch";
            service.RetryPendingSessions();

            Assert.AreEqual(2, _requests.Count);
            Assert.IsNull(service.GetCurrentSession());
        }

        [Test]
        public void OlderStartDoesNotReplaceANewerSession()
        {
            var service = CreateService();
            service.StartSession("user");
            _nextSessionId = "newer";
            service.StartSession("user");

            Assert.AreEqual(3, _requests.Count);
            Assert.AreSame(_requests[0], _requests[2]);
            Assert.AreEqual("newer", service.GetCurrentSession()?.sessionId);
            CollectionAssert.AreEqual(new[] { "newer" }, _sessionIds);
        }

        [Test]
        public void SessionEndedWhileOfflineIsNotRevived()
        {
            var service = CreateService();
            service.StartSession("user");
            service.EndSession();
            _nextSessionId = "ended";
            service.RetryPendingSessions();

            Assert.AreEqual(2, _requests.Count);
            Assert.IsNull(service.GetCurrentSession());
        }

        private SessionManagementService CreateService()
        {
            var config = new LvlUpConfig { enableGeoTracking = false };
            var runner = _runnerObject.AddComponent<Runner>();

            return new SessionManagementService(
                new LvlUpHttpClient("http://127.0.0.1:9", "test", 1f),
                config,
                runner,
                () => null,
                sessionId => _sessionIds.Add(sessionId),
                _ => { },
                () => _startedCount++)
            {
                PostSessionStartOverride = Respond
            };
        }

        private void Respond(SessionStartRequest request, Action<ApiResponse<SessionData>> callback)
        {
            _requests.Add(request);
            callback(_nextSessionId == null
                ? new ApiResponse<SessionData> { success = false, error = "offline" }
                : new ApiResponse<SessionData>
                {
                    success = true,
                    data = new SessionData { sessionId = _nextSessionId }
                });
        }

        private static IEnumerable<string> SlotKeys()
        {
            for (int i = 0; i < SavedSlots; i++)
            {
                yield return $"{StartsKey}_{i}";
                yield return $"{EndsKey}_{i}";
            }
        }
    }
}
