// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
package io.github.simplescanner.remote;

import android.util.Base64;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;

/** SimpleScanner's stream server: the address made whole, its password, and small requests. */
final class Net {
    /** The stream server's port when the address gives none (Settings tab, Listen from another device). */
    static final int DEFAULT_PORT = 8090;

    private Net() { }

    /** The address as a URL base: http:// added, and the port when none is given; null when empty. */
    static String base(String address) {
        String a = address == null ? "" : address.trim();
        if (a.isEmpty()) return null;
        if (!a.contains("://")) a = "http://" + a;
        while (a.endsWith("/")) a = a.substring(0, a.length() - 1);
        String host = a.substring(a.indexOf("://") + 3);
        if (!host.contains(":")) a += ":" + DEFAULT_PORT;
        return a;
    }

    /** The Authorization header for the password (any user name), or null when there is none. */
    static String auth(String password) {
        if (password == null || password.isEmpty()) return null;
        byte[] pair = ("phone:" + password).getBytes(StandardCharsets.UTF_8);
        return "Basic " + Base64.encodeToString(pair, Base64.NO_WRAP);
    }

    /** A GET or POST, its body as text; throws with the status for anything but 200. */
    static String request(String url, String method, String password) throws IOException {
        HttpURLConnection c = (HttpURLConnection) new URL(url).openConnection();
        c.setConnectTimeout(4000);
        c.setReadTimeout(8000);
        c.setRequestMethod(method);
        c.setUseCaches(false);
        String a = auth(password);
        if (a != null) c.setRequestProperty("Authorization", a);
        if ("POST".equals(method)) {
            // The server takes a button only with this header (another web site cannot send it).
            c.setRequestProperty("X-SimpleScanner", "1");
            c.setDoOutput(true);
            c.setFixedLengthStreamingMode(0);
            try (OutputStream out = c.getOutputStream()) {
                out.flush();
            }
        }
        try {
            int code = c.getResponseCode();
            if (code == 401) throw new IOException("401");
            if (code != 200) throw new IOException("HTTP " + code);
            try (InputStream in = c.getInputStream()) {
                ByteArrayOutputStream body = new ByteArrayOutputStream();
                byte[] buf = new byte[4096];
                int n;
                while ((n = in.read(buf)) > 0) body.write(buf, 0, n);
                return body.toString("UTF-8");
            }
        } finally {
            c.disconnect();
        }
    }
}
