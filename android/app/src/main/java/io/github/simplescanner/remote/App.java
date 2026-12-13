// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import android.app.Application;
import android.content.Context;

import java.io.PrintWriter;
import java.io.StringWriter;

/** Keeps the reason the app last stopped by itself, so the next start can show it (there is no log to read on a phone). */
public final class App extends Application {
    static final String PREFS = "remote", LAST_CRASH = "lastCrash";

    @Override
    public void onCreate() {
        super.onCreate();
        Thread.UncaughtExceptionHandler before = Thread.getDefaultUncaughtExceptionHandler();
        Thread.setDefaultUncaughtExceptionHandler((thread, error) -> {
            remember(this, error);
            if (before != null) before.uncaughtException(thread, error);
        });
    }

    /** Writes what went wrong: the error and where, short enough to show. */
    static void remember(Context context, Throwable error) {
        StringWriter trace = new StringWriter();
        error.printStackTrace(new PrintWriter(trace));
        String text = trace.toString();
        if (text.length() > 1500) text = text.substring(0, 1500);
        context.getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(LAST_CRASH, text).commit();
    }
}
