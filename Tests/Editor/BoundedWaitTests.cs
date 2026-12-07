using System.Collections;
using LvlUp.Utils;
using NUnit.Framework;

namespace LvlUp.Tests
{
    public class BoundedWaitTests
    {
        private const float TIMEOUT = 2f;

        private float _now;
        private bool _isDone;

        [SetUp]
        public void SetUp()
        {
            _now = 100f;
            _isDone = false;
        }

        [Test]
        public void DoesNotWaitWhenAlreadyDone()
        {
            _isDone = true;

            Assert.IsFalse(CreateWait().MoveNext());
        }

        [Test]
        public void EndsAsSoonAsTheConditionHolds()
        {
            IEnumerator wait = CreateWait();
            Assert.IsTrue(wait.MoveNext());

            _now += 0.5f;
            _isDone = true;

            Assert.IsFalse(wait.MoveNext());
        }

        [Test]
        public void KeepsWaitingBeforeTheLimit()
        {
            IEnumerator wait = CreateWait();
            Assert.IsTrue(wait.MoveNext());

            _now += TIMEOUT - 0.1f;

            Assert.IsTrue(wait.MoveNext());
            Assert.IsTrue(wait.MoveNext());
        }

        [Test]
        public void EndsOneFrameAfterTheLimitWhenNeverDone()
        {
            IEnumerator wait = CreateWait();
            Assert.IsTrue(wait.MoveNext());

            _now += TIMEOUT;

            Assert.IsTrue(wait.MoveNext());
            Assert.IsFalse(wait.MoveNext());
        }

        private IEnumerator CreateWait()
        {
            return BoundedWait.Until(() => _isDone, TIMEOUT, () => _now);
        }
    }
}
