// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.BaseAudioProcessor;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/**
 * Left against right, in the player: with SimpleScanner's stream in stereo (police on one side and fire on the other,
 * say), turns one side down, or off. -100 is the left alone, 0 both as they are, 100 the right alone. Takes effect at
 * once, while playing. A mono stream passes through as it is: there is nothing to balance.
 */
final class Balance extends BaseAudioProcessor {
    /** Where the slider is, -100 (left) to 100 (right); read on the player's thread. */
    static volatile int position;

    /** The left side's gain for a position. */
    static float leftGain(int p) {
        return p <= 0 ? 1f : 1f - p / 100f;
    }

    /** The right side's gain for a position. */
    static float rightGain(int p) {
        return p >= 0 ? 1f : 1f + p / 100f;
    }

    @Override
    protected AudioFormat onConfigure(AudioFormat input) throws AudioProcessor.UnhandledAudioFormatException {
        if (input.encoding != C.ENCODING_PCM_16BIT) throw new AudioProcessor.UnhandledAudioFormatException(input);
        // Mono: not used (the sink plays it as it comes).
        return input.channelCount == 2 ? input : AudioFormat.NOT_SET;
    }

    @Override
    public void queueInput(ByteBuffer input) {
        int p = position;
        float left = leftGain(p), right = rightGain(p);
        int remaining = input.remaining();
        ByteBuffer out = replaceOutputBuffer(remaining);
        input.order(ByteOrder.LITTLE_ENDIAN);
        // Frames of two 16-bit samples, left then right.
        while (input.remaining() >= 4) {
            short l = input.getShort(), r = input.getShort();
            out.putShort((short) Math.round(l * left));
            out.putShort((short) Math.round(r * right));
        }
        // Anything less than a frame (there should be none) goes through as it is.
        while (input.hasRemaining()) out.put(input.get());
        out.flip();
    }
}
