using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LvlUp.Services;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace LvlUp.Tests
{
    public class AdImpressionDirectSendTests
    {
        private string _path;
        private AdMonetizationService _service;
        private List<string> _queuedIds;
        private List<string> _posted;
        private List<Action> _backgroundWork;
        private bool _postSucceeds;

        [SetUp]
        public void SetUp()
        {
            _path = Path.Combine(Path.GetTempPath(), $"lvlup_direct_send_test_{Guid.NewGuid():N}.jsonl");
            _queuedIds = new List<string>();
            _posted = new List<string>();
            _backgroundWork = new List<Action>();
            _postSucceeds = true;

            // On a mobile build target Initialize also starts the MAX integration, which logs an error in the Editor.
            LogAssert.ignoreFailingMessages = true;
            _service = new AdMonetizationService();
            _service.Initialize((network, format, revenue, unitId, placement, creativeId, id, timestamp) =>
                _queuedIds.Add(id), _path);
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void ImpressionFromAnotherThreadIsSentWithoutTheMainThread()
        {
            UseSender(CreateContext());

            TrackOnAnotherThread();
            RunBackgroundWork();

            Assert.AreEqual(1, _posted.Count);
            Assert.AreEqual(0, _service.PendingCount);

            _service.DispatchPending();
            Assert.AreEqual(0, _queuedIds.Count, "a sent impression is not queued again");
        }

        [Test]
        public void SentRequestCarriesTheMainThreadContext()
        {
            UseSender(CreateContext());

            TrackOnAnotherThread();
            RunBackgroundWork();

            string body = _posted[0];
            StringAssert.Contains("\"userId\":\"user_1\"", body);
            StringAssert.Contains("\"sessionId\":\"session_1\"", body);
            StringAssert.Contains("\"revenueType\":\"AD_IMPRESSION\"", body);
            StringAssert.Contains("\"adFormat\":\"REWARDED\"", body);
            StringAssert.Contains("\"revenue\":0.02", body);
            StringAssert.Contains("\"deviceId\":\"device_1\"", body);
            StringAssert.Contains("\"countryCode\":\"TR\"", body);
            StringAssert.Contains("\"abTests\":{\"test_a\":\"b\"}", body);
            StringAssert.IsMatch("\"adImpressionId\":\"[0-9a-f]{32}\"", body);
        }

        [Test]
        public void ImpressionBeingSentIsNotQueuedTwice()
        {
            UseSender(CreateContext());

            TrackOnAnotherThread();
            _service.DispatchPending();

            Assert.AreEqual(0, _queuedIds.Count);
            Assert.AreEqual(1, _service.PendingCount, "stays on disk until the server has it");
        }

        [Test]
        public void FailedSendFallsBackToTheQueueWithTheSameId()
        {
            _postSucceeds = false;
            UseSender(CreateContext());

            TrackOnAnotherThread();
            RunBackgroundWork();
            _service.DispatchPending();

            Assert.AreEqual(1, _queuedIds.Count);
            StringAssert.Contains("\"adImpressionId\":\"" + _queuedIds[0] + "\"", _posted[0],
                "the backend drops the copy if the failed send did arrive");
        }

        [Test]
        public void WithoutAUserTheImpressionWaitsForTheQueue()
        {
            UseSender(null);

            TrackOnAnotherThread();
            _service.DispatchPending();

            Assert.AreEqual(0, _posted.Count);
            Assert.AreEqual(1, _queuedIds.Count);
        }

        [Test]
        public void ImpressionKilledMidSendIsReplayedOnTheNextLaunch()
        {
            UseSender(CreateContext());
            TrackOnAnotherThread();

            var relaunched = new AdMonetizationService();
            LogAssert.ignoreFailingMessages = true;
            var replayed = new List<string>();
            relaunched.Initialize((network, format, revenue, unitId, placement, creativeId, id, timestamp) =>
                replayed.Add(id), _path);
            relaunched.DispatchPending();

            Assert.AreEqual(1, replayed.Count);
        }

        [Test]
        public void MainThreadImpressionKeepsTheQueuePath()
        {
            UseSender(CreateContext());

            _service.TrackAdImpression("AppLovin", "BANNER", "unit", revenue: 0.001);

            Assert.AreEqual(0, _posted.Count);
            Assert.AreEqual(1, _queuedIds.Count);
        }

        private void UseSender(RevenueContext context)
        {
            var sender = new AdImpressionDirectSender(json =>
            {
                _posted.Add(json);
                return _postSucceeds;
            }, work => _backgroundWork.Add(work));
            sender.SetContext(context);
            _service.SetDirectSender(sender);
        }

        private void TrackOnAnotherThread()
        {
            var thread = new Thread(() =>
                _service.TrackMaxAdImpression("REWARDED", "unit", "Google AdMob", null, "creative", 0.02));
            thread.Start();
            thread.Join();
        }

        private void RunBackgroundWork()
        {
            foreach (var work in _backgroundWork)
                work();
            _backgroundWork.Clear();
        }

        private static RevenueContext CreateContext()
        {
            return new RevenueContext("user_1", "session_1", "android", "device_1", "1.4.0", "104", "TR",
                new Dictionary<string, string> { { "test_a", "b" } });
        }
    }
}
