// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.IBinder;
import android.os.PowerManager;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;

/**
 * Plays SimpleScanner's small stream (/audio?q=saver or q=smallest) with the screen off: a foreground service with
 * a notification, as a music player is. Packets: 'V' (count, predictor, index, ADPCM codes) and 'Q' (silence).
 */
public final class PlayerService extends Service {
    static final String EXTRA_URL = "url";
    private static final String CHANNEL = "playing";

    /** What the activity shows: the state, and the bytes received since the app started. */
    static volatile String state = "Stopped";
    static volatile long bytesUsed;
    static volatile boolean running;

    private volatile boolean stopping;
    private volatile HttpURLConnection connection;
    private Thread thread;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String url = intent != null ? intent.getStringExtra(EXTRA_URL) : null;
        if (url == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        showNotification();
        stopPlaying();
        stopping = false;
        running = true;
        PowerManager pm = (PowerManager) getSystemService(Context.POWER_SERVICE);
        wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "SimpleScanner:play");
        wakeLock.acquire();
        WifiManager wm = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
        if (wm != null) {
            wifiLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "SimpleScanner:play");
            wifiLock.acquire();
        }
        thread = new Thread(() -> loop(url), "SimpleScanner sound");
        thread.start();
        return START_NOT_STICKY;
    }

    private void showNotification() {
        NotificationManager nm = getSystemService(NotificationManager.class);
        nm.createNotificationChannel(new NotificationChannel(CHANNEL, "Playing", NotificationManager.IMPORTANCE_LOW));
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class),
            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        Notification n = new Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_notify)
            .setContentTitle("SimpleScanner")
            .setContentText("Listening to the scanner")
            .setContentIntent(open)
            .setOngoing(true)
            .build();
        if (Build.VERSION.SDK_INT >= 29) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);
        else startForeground(1, n);
    }

    private void loop(String url) {
        while (!stopping) {
            try {
                play(url);
            } catch (IOException | RuntimeException e) {
                // fall through: try again
            }
            if (stopping) break;
            state = "Connection lost: trying again...";
            try {
                Thread.sleep(2000);
            } catch (InterruptedException e) {
                break;
            }
        }
        state = "Stopped";
    }

    private void play(String url) throws IOException {
        state = "Connecting...";
        HttpURLConnection c = (HttpURLConnection) new URL(url).openConnection();
        c.setConnectTimeout(8000);
        c.setReadTimeout(15000);        // a keep-alive comes every 2 s, even in silence
        c.setUseCaches(false);
        connection = c;
        AudioTrack track = null;
        try (InputStream raw = c.getInputStream()) {
            int rate = 12000;
            try {
                rate = Integer.parseInt(c.getHeaderField("X-Sample-Rate"));
            } catch (NumberFormatException e) {
                // keep the default
            }
            int min = AudioTrack.getMinBufferSize(rate, AudioFormat.CHANNEL_OUT_MONO, AudioFormat.ENCODING_PCM_16BIT);
            track = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build())
                .setAudioFormat(new AudioFormat.Builder()
                    .setSampleRate(rate)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_MONO)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
                .setBufferSizeInBytes(Math.max(min, rate))     // half a second
                .setTransferMode(AudioTrack.MODE_STREAM)
                .build();
            track.play();
            state = "Playing";
            DataInputStream in = new DataInputStream(raw);
            byte[] head = new byte[5];
            byte[] codes = new byte[4096];
            short[] samples = new short[8192];
            while (!stopping) {
                int type = in.read();
                if (type < 0) return;
                if (type == 'Q') {
                    in.readFully(head, 0, 2);
                    bytesUsed += 3;
                    state = "Playing (quiet)";
                    continue;
                }
                if (type != 'V') return;            // lost the thread: connect again
                in.readFully(head, 0, 5);
                int count = (head[0] & 0xFF) | (head[1] & 0xFF) << 8;
                int predictor = (short) ((head[2] & 0xFF) | (head[3] & 0xFF) << 8);
                int index = Math.min(88, head[4] & 0xFF);
                int size = (count + 1) / 2;
                if (count > samples.length) return;
                in.readFully(codes, 0, size);
                bytesUsed += 6 + size;
                Adpcm.decode(predictor, index, codes, count, samples);
                state = "Playing";
                track.write(samples, 0, count);
            }
        } finally {
            if (track != null) {
                try {
                    track.stop();
                } catch (IllegalStateException e) {
                    // already stopped
                }
                track.release();
            }
            c.disconnect();
            connection = null;
        }
    }

    private void stopPlaying() {
        stopping = true;
        HttpURLConnection c = connection;
        if (c != null) c.disconnect();      // wakes the reading thread
        if (thread != null) {
            try {
                thread.join(1000);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
            thread = null;
        }
        if (wakeLock != null && wakeLock.isHeld()) wakeLock.release();
        if (wifiLock != null && wifiLock.isHeld()) wifiLock.release();
    }

    @Override
    public void onDestroy() {
        stopPlaying();
        running = false;
        state = "Stopped";
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }
}
