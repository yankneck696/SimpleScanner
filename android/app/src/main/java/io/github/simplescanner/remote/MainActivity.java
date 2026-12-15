// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import android.app.Activity;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.res.ColorStateList;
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
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.IOException;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * SimpleScanner on a phone, through its stream server (Settings tab, Listen from another device): each radio's display
 * from /status once a second, the calls heard lately, Listen for its MP3 stream, and Scan, Skip and Avoid.
 */
public final class MainActivity extends Activity {
    private static final int BG = Color.parseColor("#15181D"), CARD = Color.parseColor("#0D1A12"),
        EDGE = Color.parseColor("#24352A"), OPEN = Color.parseColor("#3FAE6A"), LCD = Color.parseColor("#9FFFC0"),
        TEXT = Color.parseColor("#E8E8E8"), DIM = Color.parseColor("#A9C2B3"), AMBER = Color.parseColor("#FFD58A"),
        RED = Color.parseColor("#FF8A8A"), GREEN_BUTTON = Color.parseColor("#2F7D4F"), RED_BUTTON = Color.parseColor("#8A3A3A"),
        GREY_BUTTON = Color.parseColor("#3A3F47");

    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService net = Executors.newSingleThreadExecutor();
    private SharedPreferences prefs;
    private EditText address, password;
    private TextView state, used, statusLine, problem, balanceText, balanceHint;
    private Boolean streamStereo;      // from /status: the PC's stream keeps left and right (null: not known yet)
    private LinearLayout radios;
    private boolean visible, fetching;
    private double statusMegabytes;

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

        state = text("Stopped", 14, DIM);
        state.setPadding(0, dp(4), 0, 0);
        page.addView(state);
        used = text("", 13, DIM);
        page.addView(used);
        // What went wrong last: the player's error, or why the app stopped by itself. Tap to clear.
        problem = text("", 12, RED);
        problem.setPadding(0, dp(6), 0, 0);
        problem.setOnClickListener(v -> {
            prefs.edit().remove(App.LAST_CRASH).apply();
            PlayerService.lastError = null;
            problem.setText("");
        });
        page.addView(problem);

        // Balance: left against right, for a stereo stream (police on one side, fire on the other, say).
        balanceText = text("", 13, DIM);
        balanceText.setPadding(0, dp(12), 0, 0);
        page.addView(balanceText);
        SeekBar balance = new SeekBar(this);
        balance.setMax(200);
        Balance.position = prefs.getInt("balance", 0);
        balance.setProgress(Balance.position + 100);
        balance.setProgressTintList(ColorStateList.valueOf(OPEN));
        balance.setThumbTintList(ColorStateList.valueOf(LCD));
        balance.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override
            public void onProgressChanged(SeekBar bar, int progress, boolean fromUser) {
                int p = progress - 100;
                if (Math.abs(p) < 6) p = 0;         // a little catch at the middle
                Balance.position = p;
                showBalance();
            }

            @Override
            public void onStartTrackingTouch(SeekBar bar) { }

            @Override
            public void onStopTrackingTouch(SeekBar bar) {
                if (Balance.position == 0) bar.setProgress(100);
                prefs.edit().putInt("balance", Balance.position).apply();
            }
        });
        page.addView(balance);
        balanceHint = text("", 12, Color.GRAY);
        page.addView(balanceHint);
        showBalance();

        radios = new LinearLayout(this);
        radios.setOrientation(LinearLayout.VERTICAL);
        radios.setPadding(0, dp(12), 0, 0);
        page.addView(radios);
        statusLine = text("Type SimpleScanner's address below.", 14, DIM);
        page.addView(statusLine);

        page.addView(label("Address (Settings tab, Listen from another device)"));
        address = edit(prefs.getString("address", ""), "192.168.1.20:8090", InputType.TYPE_TEXT_VARIATION_URI);
        page.addView(address);
        page.addView(label("Password (if the stream server has one)"));
        password = edit(prefs.getString("password", ""), "", InputType.TYPE_TEXT_VARIATION_PASSWORD);
        page.addView(password);
        Button save = button("Connect", GREY_BUTTON);
        save.setOnClickListener(v -> {
            prefs.edit().putString("address", address.getText().toString().trim())
                .putString("password", password.getText().toString()).apply();
            fetchStatus();
        });
        LinearLayout.LayoutParams saveSize = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(48));
        saveSize.topMargin = dp(10);
        page.addView(save, saveSize);

        TextView note = text("Away from home, connect the phone and the computer with a VPN such as Tailscale and use the "
            + "computer's VPN address. Set a password on the stream server if others share your network.", 12, Color.GRAY);
        note.setPadding(0, dp(16), 0, 0);
        page.addView(note);

        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(BG);
        scroll.addView(page);
        setContentView(scroll);

        if (Build.VERSION.SDK_INT >= 33) requestPermissions(new String[] {"android.permission.POST_NOTIFICATIONS"}, 1);
        showPlayer();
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
    }

    // Once a second while in view: the displays, and the player's state.
    private void tick() {
        if (!visible) return;
        fetchStatus();
        showPlayer();
        ui.postDelayed(this::tick, 1000);
    }

    // What the balance does now, and whether it can: only a stereo stream has two sides to balance.
    private void showBalance() {
        int p = Balance.position;
        String where = p == 0 ? "both sides"
            : p == -100 ? "left only" : p == 100 ? "right only"
            : p < 0 ? "right at " + (100 + p) + "%" : "left at " + (100 - p) + "%";
        balanceText.setText("Balance: " + where);
        balanceHint.setText(Boolean.FALSE.equals(streamStereo)
            ? "SimpleScanner's stream is mono: set Sound to Stereo under Listen from another device (its Settings tab) for the balance to work."
            : "");
    }

    private String base() {
        return Net.base(prefs.getString("address", ""));
    }

    private String pass() {
        return prefs.getString("password", "");
    }

    private void showPlayer() {
        state.setText(PlayerService.playingUrl == null ? "Stopped" : PlayerService.state);
        double mb = PlayerService.megabytesNow() + statusMegabytes;
        used.setText(mb < 0.01 ? "" : String.format(Locale.US, "Data used: about %.1f MB", mb));
        String crash = prefs.getString(App.LAST_CRASH, null), error = PlayerService.lastError;
        problem.setText(crash != null ? "The app stopped last time (tap to clear):\n" + crash
            : error != null ? "Player: " + error + " (tap to clear)" : "");
    }

    private void fetchStatus() {
        String b = base();
        if (b == null || fetching) return;
        fetching = true;
        String p = pass();
        net.execute(() -> {
            String error = null;
            JSONArray list = null;
            try {
                String body = Net.request(b + "/status", "GET", p);
                statusMegabytes += (body.length() + 200) / 1e6;
                list = new JSONObject(body).getJSONArray("radios");
            } catch (IOException e) {
                error = "401".equals(e.getMessage())
                    ? "SimpleScanner asks for a password: type the stream server's password and press Connect."
                    : "Cannot reach SimpleScanner at " + b + ". Is its stream server on (Settings tab)?";
            } catch (Exception e) {
                error = "SimpleScanner answered with something unexpected. Is the address the stream server's?";
            }
            JSONArray got = list;
            String why = error;
            ui.post(() -> {
                fetching = false;
                if (got != null) showRadios(got);
                else {
                    radios.removeAllViews();
                    statusLine.setText(why);
                }
            });
        });
    }

    private void showRadios(JSONArray list) {
        radios.removeAllViews();
        if (list.length() > 0) {
            JSONObject first = list.optJSONObject(0);
            // An older SimpleScanner says nothing of stereo: its stream is mono.
            streamStereo = first != null && first.optBoolean("stereo", false);
            showBalance();
        }
        statusLine.setText(list.length() == 0 ? "No radios." : "");
        for (int k = 0; k < list.length(); k++) {
            JSONObject r = list.optJSONObject(k);
            if (r != null) radios.addView(card(r));
        }
    }

    // One radio: its display, as in SimpleScanner, the calls heard lately, and its buttons.
    private View card(JSONObject r) {
        boolean on = r.optBoolean("on"), open = r.optBoolean("open");
        String path = r.optString("path");
        JSONObject d = r.optJSONObject("detail");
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

        String activity = !on ? "Off" : d != null ? d.optString("activity") : r.optBoolean("scanning") ? "Scanning" : "";
        c.addView(row(r.optString("name"), activity));
        if (d != null) {
            TextView hz = text(on ? String.format(Locale.US, "%.4f MHz", d.optDouble("hz") / 1e6) : "—", 30, LCD);
            hz.setTypeface(Typeface.MONOSPACE);
            c.addView(hz);
            addIf(c, d.optString("channel"), 18, Color.parseColor("#E8FFF0"), true);
            addIf(c, d.optString("who"), 14, DIM, false);
            addIf(c, d.optString("info"), 14, DIM, false);
            String digital = d.optString("digital");
            boolean encrypted = d.optBoolean("encrypted");
            if (!digital.isEmpty()) addIf(c, digital + (encrypted ? " (encrypted)" : ""), 14, encrypted ? RED : AMBER, false);
        } else {
            // An older SimpleScanner: the one line its page shows.
            addIf(c, on ? r.optString("title") : "Off", 18, LCD, true);
        }
        double level = r.optDouble("level", -140);
        View meters = row(d != null ? d.optString("mode") : "", Math.round(level) + " dB");
        meters.setPadding(0, dp(6), 0, 0);
        c.addView(meters);
        ProgressBar bar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        bar.setMax(90);
        bar.setProgress((int) Math.max(0, Math.min(90, level + 130)));
        bar.setProgressTintList(ColorStateList.valueOf(OPEN));
        c.addView(bar);

        // Its buttons: Listen (or Stop), Scan (or Stop), Skip, Avoid.
        String streamUrl = base() + path;
        boolean listening = streamUrl.equals(PlayerService.playingUrl);
        LinearLayout buttons = new LinearLayout(this);
        buttons.setPadding(0, dp(10), 0, 0);
        Button listen = button(listening ? "Stop" : "Listen", listening ? RED_BUTTON : GREEN_BUTTON);
        listen.setOnClickListener(v -> toggleListen(streamUrl, r.optString("name"), r.optInt("kbps", 32)));
        buttons.addView(listen, weight());
        if (on) {
            boolean scanning = r.optBoolean("scanning");
            Button scan = button(scanning ? "Stop" : "Scan", GREY_BUTTON);
            scan.setOnClickListener(v -> press(path, "scan"));
            buttons.addView(scan, weight());
            Button skip = button("Skip", GREY_BUTTON);
            skip.setEnabled(r.optBoolean("canSkip"));
            skip.setAlpha(skip.isEnabled() ? 1f : 0.4f);
            skip.setOnClickListener(v -> press(path, "skip"));
            buttons.addView(skip, weight());
            Button avoid = button("Avoid", GREY_BUTTON);
            avoid.setEnabled(r.optBoolean("canAvoid"));
            avoid.setAlpha(avoid.isEnabled() ? 1f : 0.4f);
            avoid.setOnClickListener(v -> press(path, "avoid"));
            buttons.addView(avoid, weight());
        }
        c.addView(buttons);

        // The calls heard lately: the last three.
        JSONArray calls = r.optJSONArray("calls");
        if (calls != null && calls.length() > 0) {
            TextView head = text("Heard lately", 12, Color.GRAY);
            head.setPadding(0, dp(10), 0, dp(2));
            c.addView(head);
            for (int k = 0; k < Math.min(3, calls.length()); k++) {
                JSONObject call = calls.optJSONObject(k);
                if (call == null) continue;
                String at = call.optString("at");
                String time = at.length() >= 16 ? localTime(at) : "";
                c.addView(text(time + "  " + call.optString("title") + "  (" + call.optInt("seconds") + " s)", 13, DIM));
            }
        }
        return c;
    }

    // "2026-12-13T13:05:09Z" as this phone's time of day.
    private static String localTime(String utc) {
        try {
            java.text.SimpleDateFormat in = new java.text.SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
            in.setTimeZone(java.util.TimeZone.getTimeZone("UTC"));
            java.util.Date d = in.parse(utc);
            return new java.text.SimpleDateFormat("HH:mm", Locale.getDefault()).format(d);
        } catch (Exception e) {
            return "";
        }
    }

    private void toggleListen(String url, String name, int kbps) {
        Intent service = new Intent(this, PlayerService.class);
        if (url.equals(PlayerService.playingUrl)) {
            stopService(service);
            PlayerService.playingUrl = null;
        } else {
            service.putExtra(PlayerService.EXTRA_URL, url);
            service.putExtra(PlayerService.EXTRA_PASSWORD, pass());
            service.putExtra(PlayerService.EXTRA_NAME, name);
            service.putExtra(PlayerService.EXTRA_KBPS, kbps);
            startForegroundService(service);
            PlayerService.playingUrl = url;
        }
        showPlayer();
        fetchStatus();
    }

    // A button: POST /radioN/scan, /skip or /avoid; SimpleScanner does it as its own button would.
    private void press(String path, String action) {
        String b = base();
        if (b == null) return;
        String p = pass();
        net.execute(() -> {
            String message = null;
            try {
                JSONObject answer = new JSONObject(Net.request(b + path + "/" + action, "POST", p));
                if (!answer.optBoolean("ok")) message = answer.optString("message", "It could not be done.");
            } catch (Exception e) {
                message = "SimpleScanner did not answer.";
            }
            String m = message;
            ui.post(() -> {
                if (m != null) Toast.makeText(this, m, Toast.LENGTH_SHORT).show();
                fetchStatus();
            });
        });
    }

    private LinearLayout.LayoutParams weight() {
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(0, dp(44), 1);
        p.rightMargin = dp(6);
        return p;
    }

    private Button button(String s, int color) {
        Button b = new Button(this);
        b.setText(s);
        b.setAllCaps(false);
        b.setTextColor(Color.WHITE);
        b.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15);
        b.setPadding(0, 0, 0, 0);
        GradientDrawable bg = new GradientDrawable();
        bg.setCornerRadius(dp(10));
        bg.setColor(color);
        b.setBackground(bg);
        return b;
    }

    private EditText edit(String value, String hint, int variation) {
        EditText e = new EditText(this);
        e.setSingleLine(true);
        e.setInputType(InputType.TYPE_CLASS_TEXT | variation);
        e.setTextColor(TEXT);
        e.setHint(hint);
        e.setHintTextColor(Color.GRAY);
        e.setText(value);
        return e;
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
        r.setGravity(Gravity.END);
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
