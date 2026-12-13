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
import android.media.MediaPlayer;
import android.net.Uri;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;

import java.util.HashMap;
import java.util.Map;

/**
 * Plays one radio's MP3 stream from SimpleScanner's stream server (/radio1 and so on) with the screen off: a
 * foreground service with a notification, as a music player is. Connects again by itself if the sound breaks off.
 */
public final class PlayerService extends Service {
    static final String EXTRA_URL = "url", EXTRA_PASSWORD = "password", EXTRA_NAME = "name", EXTRA_KBPS = "kbps";
    private static final String CHANNEL = "playing";

    /** What the activity shows: the radio playing (its stream's URL), the state, and the data used, about. */
    static volatile String playingUrl;
    static volatile String state = "Stopped";
    static volatile double megabytes;

    private final Handler main = new Handler(Looper.getMainLooper());
    private MediaPlayer player;
    private String url, password, name;
    private static volatile int kbps;
    private static volatile long playingSince;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null || intent.getStringExtra(EXTRA_URL) == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        url = intent.getStringExtra(EXTRA_URL);
        password = intent.getStringExtra(EXTRA_PASSWORD);
        name = intent.getStringExtra(EXTRA_NAME);
        kbps = intent.getIntExtra(EXTRA_KBPS, 32);
        showNotification();
        if (wakeLock == null) {
            PowerManager pm = (PowerManager) getSystemService(Context.POWER_SERVICE);
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "SimpleScanner:play");
            wakeLock.acquire();
            WifiManager wm = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wm != null) {
                wifiLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "SimpleScanner:play");
                wifiLock.acquire();
            }
        }
        playingUrl = url;
        start();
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
            .setContentText(name == null ? "Listening" : "Listening to " + name)
            .setContentIntent(open)
            .setOngoing(true)
            .build();
        if (Build.VERSION.SDK_INT >= 29) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);
        else startForeground(1, n);
    }

    private void start() {
        release();
        state = "Connecting...";
        MediaPlayer p = new MediaPlayer();
        player = p;
        p.setAudioAttributes(new AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build());
        try {
            Map<String, String> headers = new HashMap<>();
            String a = Net.auth(password);
            if (a != null) headers.put("Authorization", a);
            p.setDataSource(this, Uri.parse(url), headers);
        } catch (Exception e) {
            retry("Cannot open the stream: trying again...");
            return;
        }
        p.setOnPreparedListener(mp -> {
            if (mp != player) return;
            mp.start();
            playingSince = SystemClock.elapsedRealtime();
            state = "Playing";
        });
        p.setOnErrorListener((mp, what, extra) -> {
            if (mp == player) retry("The sound broke off: trying again...");
            return true;
        });
        p.setOnCompletionListener(mp -> {
            if (mp == player) retry("The stream ended: trying again...");
        });
        p.prepareAsync();
    }

    private void retry(String why) {
        count();
        release();
        state = why;
        main.postDelayed(() -> {
            if (playingUrl != null && playingUrl.equals(url)) start();
        }, 3000);
    }

    // The data used, about: the stream's bitrate for the time it played.
    private void count() {
        if (playingSince > 0) {
            megabytes += (SystemClock.elapsedRealtime() - playingSince) / 1000.0 * kbps / 8 / 1000;
            playingSince = 0;
        }
    }

    /** The data used so far, about, with the time playing now. */
    static double megabytesNow() {
        long since = playingSince;
        return megabytes + (since > 0 ? (SystemClock.elapsedRealtime() - since) / 1000.0 * kbps / 8 / 1000 : 0);
    }

    private void release() {
        if (player != null) {
            MediaPlayer p = player;
            player = null;
            try {
                p.reset();
            } catch (IllegalStateException e) {
                // already gone
            }
            p.release();
        }
    }

    @Override
    public void onDestroy() {
        main.removeCallbacksAndMessages(null);
        count();
        release();
        playingUrl = null;
        state = "Stopped";
        if (wakeLock != null && wakeLock.isHeld()) wakeLock.release();
        if (wifiLock != null && wifiLock.isHeld()) wifiLock.release();
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }
}
