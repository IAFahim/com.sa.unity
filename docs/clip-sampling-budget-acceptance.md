# Clip sampling budget acceptance

- Preserve the existing maximum, frame math, sampling rates, and outcomes for successful bakes.
- Report clip name, actual attempted sample rate, bone count, frames, samples, requested bytes, and the exact cap when the budget rejects a clip. Distinguish unrepresentable frame counts. Point to the real Sample Rate field or splitting the clip, not an imaginary budget slider.
- A generated 85-second linear clip sampled at 120 Hz with 69 bones must exercise the actual baker error. Planned counts: 10,201 frames, 703,869 samples, 270,285,696 bytes requested vs 268,435,456 bytes allowed. The old generic error, or a planted omission of the actual rate, must fail this test. A 68-bone boundary control must fit.
- Keep the adaptive and ordinary success cases green. Attach exact Unity/CI results and independent review responses to the PR.
- No licensed asset files in the patch or artifacts. A synthetic fixture does not certify the licensed Frank Rogue examples.
