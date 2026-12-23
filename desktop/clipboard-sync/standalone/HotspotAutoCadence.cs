// SPDX-License-Identifier: LGPL-2.1-or-later

namespace Penguin.ClipboardSync {
 internal sealed class HotspotAutoCadence {
  const long IntervalMs = 60_000;
  internal sealed class Round { }
  readonly object gate = new();
  long? due;
  Round running;

  internal bool SetEnabled(bool enabled, long now) {
   lock (gate) {
    if (enabled == due.HasValue) return false;
    due = enabled ? now + IntervalMs : null;
    running = null;
    return true;
   }
  }

  internal Round Begin(long now) {
   lock (gate) {
    if (!due.HasValue || now < due.Value || running != null) return null;
    due = now + IntervalMs;
    return running = new Round();
   }
  }

  internal bool IsCurrent(Round round) {
   lock (gate) return running == round;
  }

  internal void Finish(Round round) {
   lock (gate) {
    if (running == round) running = null;
   }
  }
 }
}
