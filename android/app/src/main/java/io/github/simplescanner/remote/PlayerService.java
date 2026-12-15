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
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;

import androidx.media3.common.AudioAttributes;
import androidx.media3.common.C;
import androidx.media3.common.MediaItem;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.datasource.DefaultHttpDataSource;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DefaultAudioSink;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.source.ProgressiveMediaSource;

import java.util.HashMap;
import java.util.Map;

/**
 * Plays one radio's MP3 stream from SimpleScanner's stream server (/radio1 and so on) with the screen off: a
 * foreground service with a notification, as a music player is, through ExoPlayer. Connects again by itself if the
 * sound breaks off; what went wrong is shown in the app.
 */
public final class PlayerService extends Service {
    static final String EXTRA_URL = "url", EXTRA_PASSWORD = "password", EXTRA_NAME = "name", EXTRA_KBPS = "kbps";
    private static final String CHANNEL = "playing";

    /** What the activity shows: the radio playing (its stream's URL), the state, and the data used, about. */
    static volatile String playingUrl;
    static volatile String state = "Stopped";
    /** The last thing that went wrong while playing, for the app to show; null when none. */
    static volatile String lastError;
    static volatile double megabytes;
    private static volatile int kbps;
    private static volatile long playingSince;

    private final Handler main = new Handler(Looper.getMainLooper());
    private ExoPlayer player;
    private String url, password, name;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        try {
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
            lastError = null;
            start();
        } catch (RuntimeException e) {
            // Shown in the app rather than lost: there is no log to read on a phone.
            lastError = "The player could not start: " + e;
            App.remember(this, e);
            playingUrl = null;
            stopSelf();
        }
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
        Map<String, String> headers = new HashMap<>();
        String a = Net.auth(password);
        if (a != null) headers.put("Authorization", a);
        DefaultHttpDataSource.Factory http = new DefaultHttpDataSource.Factory()
            .setUserAgent("SimpleScanner Remote")
            .setConnectTimeoutMs(8000)
            .setReadTimeoutMs(15000)
            .setDefaultRequestProperties(headers);
        // A live stream: start after a second in hand rather than the usual two and a half.
        DefaultLoadControl load = new DefaultLoadControl.Builder()
            .setBufferDurationsMs(2000, 8000, 1000, 2000)
            .build();
        // The Balance between left and right, in the player's own sound path.
        DefaultRenderersFactory renderers = new DefaultRenderersFactory(this) {
            @Override
            protected AudioSink buildAudioSink(Context context, boolean enableFloatOutput, boolean enableAudioTrackPlaybackParams) {
                return new DefaultAudioSink.Builder(context)
                    .setAudioProcessors(new AudioProcessor[] {new Balance()})
                    .build();
            }
        };
        ExoPlayer p = new ExoPlayer.Builder(this, renderers)
            .setLoadControl(load)
            .setMediaSourceFactory(new ProgressiveMediaSource.Factory(http))
            .build();
        player = p;
        p.setAudioAttributes(new AudioAttributes.Builder()
            .setUsage(C.USAGE_MEDIA)
            .setContentType(C.AUDIO_CONTENT_TYPE_SPEECH).build(), false);
        p.addListener(new Player.Listener() {
            @Override
            public void onPlaybackStateChanged(int playbackState) {
                if (p != player) return;
                if (playbackState == Player.STATE_BUFFERING) state = "Buffering...";
                else if (playbackState == Player.STATE_READY) {
                    state = "Playing";
                    if (playingSince == 0) playingSince = SystemClock.elapsedRealtime();
                } else if (playbackState == Player.STATE_ENDED) retry("The stream ended: trying again...");
            }

            @Override
            public void onPlayerError(PlaybackException error) {
                if (p != player) return;
                Throwable cause = error.getCause();
                lastError = error.getErrorCodeName() + (cause != null ? ": " + cause.getMessage() : "");
                retry("The sound broke off: trying again...");
            }
        });
        p.setMediaItem(MediaItem.fromUri(url));
        p.setPlayWhenReady(true);
        p.prepare();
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
    private static void count() {
        long since = playingSince;
        if (since > 0) {
            megabytes += (SystemClock.elapsedRealtime() - since) / 1000.0 * kbps / 8 / 1000;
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
            ExoPlayer p = player;
            player = null;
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
