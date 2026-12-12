// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import android.app.Activity;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * SimpleScanner on a phone: each radio's display (frequency, channel, who, talkgroup, level), read from /status once
 * a second, and Play for the small stream. The address is the one SimpleScanner's Settings tab shows under STREAM.
 */
public final class MainActivity extends Activity {
    private static final int BG = Color.parseColor("#15181D"), CARD = Color.parseColor("#0D1A12"),
        EDGE = Color.parseColor("#24352A"), OPEN = Color.parseColor("#3FAE6A"), LCD = Color.parseColor("#9FFFC0"),
        TEXT = Color.parseColor("#E8E8E8"), DIM = Color.parseColor("#A9C2B3"), AMBER = Color.parseColor("#FFD58A"),
        RED = Color.parseColor("#FF8A8A");
    private static final String[] QUALITIES = {"saver", "smallest"};
    private static final String[] QUALITY_NAMES = {
        "Data saver: about 22 MB an hour of talk", "Smallest: about 15 MB an hour of talk"};

    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService net = Executors.newSingleThreadExecutor();
    private SharedPreferences prefs;
    private EditText address;
    private Spinner quality;
    private Button play;
    private TextView state, used, statusLine;
    private LinearLayout radios;
    private boolean visible, fetching;
    private long statusBytes;

    @Override
    protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        prefs = getSharedPreferences("remote", MODE_PRIVATE);
        getWindow().setStatusBarColor(BG);

        LinearLayout page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setPadding(dp(16), dp(16), dp(16), dp(24));
        page.setBackgroundColor(BG);

        TextView title = text("SimpleScanner", 22, TEXT);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        page.addView(title);

        radios = new LinearLayout(this);
        radios.setOrientation(LinearLayout.VERTICAL);
        radios.setPadding(0, dp(12), 0, 0);
        page.addView(radios);
        statusLine = text("Not connected yet.", 14, DIM);
        page.addView(statusLine);

        play = new Button(this);
        play.setTextSize(TypedValue.COMPLEX_UNIT_SP, 20);
        play.setTextColor(Color.WHITE);
        play.setAllCaps(false);
        LinearLayout.LayoutParams playSize = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(64));
        playSize.topMargin = dp(16);
        page.addView(play, playSize);
        play.setOnClickListener(v -> togglePlay());

        state = text("Stopped", 14, DIM);
        state.setGravity(Gravity.CENTER);
        state.setPadding(0, dp(8), 0, 0);
        page.addView(state);
        used = text("", 13, DIM);
        used.setGravity(Gravity.CENTER);
        page.addView(used);

        page.addView(label("Quality"));
        quality = new Spinner(this);
        ArrayAdapter<String> names = new ArrayAdapter<>(this, android.R.layout.simple_spinner_dropdown_item, QUALITY_NAMES);
        quality.setAdapter(names);
        quality.setSelection(Math.max(0, java.util.Arrays.asList(QUALITIES).indexOf(prefs.getString("quality", "saver"))));
        page.addView(quality);

        page.addView(label("SimpleScanner's address (Settings tab, STREAM)"));
        address = new EditText(this);
        address.setSingleLine(true);
        address.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        address.setImeOptions(EditorInfo.IME_ACTION_DONE);
        address.setTextColor(TEXT);
        address.setHint("192.168.1.20:8765");
        address.setHintTextColor(Color.GRAY);
        address.setText(prefs.getString("address", ""));
        address.setOnEditorActionListener((v, id, e) -> {
            prefs.edit().putString("address", address.getText().toString().trim()).apply();
            fetchStatus();
            return false;
        });
        page.addView(address);

        TextView note = text("Away from home, connect the phone and this computer with a VPN such as Tailscale, then use the "
            + "computer's VPN address. The stream has no password: do not open its port to the internet.", 12, Color.GRAY);
        note.setPadding(0, dp(16), 0, 0);
        page.addView(note);

        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(BG);
        scroll.addView(page);
        setContentView(scroll);

        if (Build.VERSION.SDK_INT >= 33) requestPermissions(new String[] {"android.permission.POST_NOTIFICATIONS"}, 1);
        showPlay();
    }

    @Override
    protected void onResume() {
        super.onResume();
        visible = true;
        tick();
    }

    @Override
    protected void onPause() {
        super.onPause();
        visible = false;
        prefs.edit().putString("address", address.getText().toString().trim()).apply();
    }

    // Once a second while in view: the displays, and the player's state.
    private void tick() {
        if (!visible) return;
        fetchStatus();
        showPlay();
        ui.postDelayed(this::tick, 1000);
    }

    /** The address as a URL base: http:// added, and the stream's port when none is given. */
    private String base() {
        String a = address.getText().toString().trim();
        if (a.isEmpty()) return null;
        if (!a.contains("://")) a = "http://" + a;
        if (a.endsWith("/")) a = a.substring(0, a.length() - 1);
        String host = a.substring(a.indexOf("://") + 3);
        if (!host.contains(":")) a += ":8765";
        return a;
    }

    private void togglePlay() {
        Intent service = new Intent(this, PlayerService.class);
        if (PlayerService.running) {
            stopService(service);
            PlayerService.running = false;
        } else {
            String b = base();
            if (b == null) {
                statusLine.setText("Type SimpleScanner's address first.");
                return;
            }
            String q = QUALITIES[Math.max(0, quality.getSelectedItemPosition())];
            prefs.edit().putString("address", address.getText().toString().trim()).putString("quality", q).apply();
            service.putExtra(PlayerService.EXTRA_URL, b + "/audio?q=" + q);
            startForegroundService(service);
            PlayerService.running = true;
        }
        showPlay();
    }

    private void showPlay() {
        boolean on = PlayerService.running;
        play.setText(on ? "Stop" : "Play");
        GradientDrawable bg = new GradientDrawable();
        bg.setCornerRadius(dp(14));
        bg.setColor(Color.parseColor(on ? "#8A3A3A" : "#2F7D4F"));
        play.setBackground(bg);
        state.setText(PlayerService.state);
        long total = PlayerService.bytesUsed + statusBytes;
        used.setText(total == 0 ? "" : "Data used: " + (total < 1_000_000
            ? (total / 1000) + " kB" : String.format(Locale.US, "%.1f MB", total / 1e6)));
    }

    private void fetchStatus() {
        String b = base();
        if (b == null || fetching) return;
        fetching = true;
        net.execute(() -> {
            String error = null;
            JSONArray list = null;
            try {
                HttpURLConnection c = (HttpURLConnection) new URL(b + "/status").openConnection();
                c.setConnectTimeout(4000);
                c.setReadTimeout(4000);
                try (InputStream in = c.getInputStream()) {
                    ByteArrayOutputStream body = new ByteArrayOutputStream();
                    byte[] buf = new byte[4096];
                    int n;
                    while ((n = in.read(buf)) > 0) body.write(buf, 0, n);
                    statusBytes += body.size() + 150;       // and the headers, about
                    list = new JSONObject(body.toString("UTF-8")).getJSONArray("radios");
                } finally {
                    c.disconnect();
                }
            } catch (Exception e) {
                error = "Cannot reach SimpleScanner at " + b + ". Is Stream switched on in its Settings tab?";
            }
            JSONArray got = list;
            String why = error;
            ui.post(() -> {
                fetching = false;
                if (got != null) showRadios(got);
                else statusLine.setText(why);
            });
        });
    }

    private void showRadios(JSONArray list) {
        radios.removeAllViews();
        statusLine.setText(list.length() == 0 ? "No radios." : "");
        for (int k = 0; k < list.length(); k++) {
            JSONObject r = list.optJSONObject(k);
            if (r != null) radios.addView(card(r));
        }
    }

    // One radio, as its display in SimpleScanner shows it.
    private View card(JSONObject r) {
        boolean on = r.optBoolean("on"), open = r.optBoolean("open"), encrypted = r.optBoolean("encrypted");
        LinearLayout c = new LinearLayout(this);
        c.setOrientation(LinearLayout.VERTICAL);
        c.setPadding(dp(14), dp(10), dp(14), dp(12));
        GradientDrawable bg = new GradientDrawable();
        bg.setCornerRadius(dp(12));
        bg.setColor(CARD);
        bg.setStroke(dp(open ? 2 : 1), open ? OPEN : EDGE);
        c.setBackground(bg);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = dp(12);
        c.setLayoutParams(lp);

        c.addView(row(r.optString("name"), on ? r.optString("activity") : "Off"));
        TextView hz = text(on ? String.format(Locale.US, "%.4f MHz", r.optDouble("hz") / 1e6) : "—", 30, LCD);
        hz.setTypeface(Typeface.MONOSPACE);
        c.addView(hz);
        addIf(c, r.optString("channel"), 18, Color.parseColor("#E8FFF0"), true);
        addIf(c, r.optString("detail"), 14, DIM, false);
        addIf(c, r.optString("info"), 14, DIM, false);
        String digital = r.optString("digital");
        if (!digital.isEmpty()) addIf(c, digital + (encrypted ? " (encrypted)" : ""), 14, encrypted ? RED : AMBER, false);
        double level = r.optDouble("levelDb", -140);
        View meters = row(r.optString("mode"), Math.round(level) + " dB");
        meters.setPadding(0, dp(6), 0, 0);
        c.addView(meters);
        ProgressBar bar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        bar.setMax(90);
        bar.setProgress((int) Math.max(0, Math.min(90, level + 130)));
        bar.setProgressTintList(android.content.res.ColorStateList.valueOf(OPEN));
        c.addView(bar);
        addIf(c, r.optString("status"), 13, DIM, false);
        return c;
    }

    private void addIf(LinearLayout c, String s, int sp, int color, boolean bold) {
        if (s == null || s.isEmpty()) return;
        TextView t = text(s, sp, color);
        if (bold) t.setTypeface(Typeface.DEFAULT_BOLD);
        c.addView(t);
    }

    private View row(String left, String right) {
        LinearLayout row = new LinearLayout(this);
        TextView l = text(left, 13, DIM), r = text(right, 13, DIM);
        row.addView(l, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        row.addView(r);
        return row;
    }

    private TextView label(String s) {
        TextView t = text(s, 13, Color.GRAY);
        t.setPadding(0, dp(20), 0, dp(4));
        return t;
    }

    private TextView text(String s, int sp, int color) {
        TextView t = new TextView(this);
        t.setText(s);
        t.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        t.setTextColor(color);
        return t;
    }

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    @Override
    protected void onDestroy() {
        net.shutdownNow();
        super.onDestroy();
    }
}
