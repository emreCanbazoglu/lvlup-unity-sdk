using System;
using System.Collections;

namespace LvlUp.Utils
{
    /// <summary>
    /// Coroutine wait that ends when a condition holds or a time limit passes, whichever is first.
    /// </summary>
    internal static class BoundedWait
    {
        /// <param name="isDone">Condition to wait for.</param>
        /// <param name="timeoutSeconds">Longest wait, measured with <paramref name="clock"/>.</param>
        /// <param name="clock">Current time in seconds. Pass real time, so a paused Time.timeScale cannot stall the wait.</param>
        public static IEnumerator Until(Func<bool> isDone, float timeoutSeconds, Func<float> clock)
        {
            float startTime = clock();

            while (!isDone())
            {
                // Checked before the yield so there is always one more frame after the limit passes:
                // a long loading frame can use up the whole limit while the result is already waiting
                // to be delivered on the next frame.
                bool isLastFrame = clock() - startTime >= timeoutSeconds;

                yield return null;

                if (isLastFrame)
                    yield break;
            }
        }
    }
}
