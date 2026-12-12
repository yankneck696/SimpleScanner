// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

/** IMA ADPCM, as SimpleScanner's CompactEncoder sends it: 4 bits a sample, the first of a byte in its low bits. */
final class Adpcm {
    private static final int[] INDEX = {-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8};
    private static final int[] STEPS = {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107,
        118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876,
        963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
        5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385,
        24623, 27086, 29794, 32767,
    };

    private Adpcm() { }

    /** One voice packet's samples: its decoder state at the first sample, and the 4-bit codes. */
    static void decode(int predictor, int index, byte[] codes, int count, short[] out) {
        for (int k = 0; k < count; k++) {
            int b = codes[k >> 1] & 0xFF;
            int nibble = (k & 1) == 0 ? b & 0xF : b >> 4;
            int step = STEPS[index];
            int diff = step >> 3;
            if ((nibble & 4) != 0) diff += step;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 1) != 0) diff += step >> 2;
            predictor = (nibble & 8) != 0 ? predictor - diff : predictor + diff;
            predictor = Math.max(-32768, Math.min(32767, predictor));
            index = Math.max(0, Math.min(88, index + INDEX[nibble]));
            out[k] = (short) predictor;
        }
    }
}
