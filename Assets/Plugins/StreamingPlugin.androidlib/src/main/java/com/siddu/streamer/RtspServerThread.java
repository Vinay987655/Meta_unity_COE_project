package com.siddu.streamer;

import android.util.Base64;
import android.util.Log;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Random;
import java.util.concurrent.CopyOnWriteArrayList;

public class RtspServerThread extends Thread {

    private static final String TAG = "RtspServer";
    private static final int RTP_HEADER_SIZE = 12;
    private static final int MAX_RTP_PAYLOAD = 1400;

    private final int port;
    private ServerSocket serverSocket;
    private volatile boolean running = false;

    private final List<ClientSession> clients = new CopyOnWriteArrayList<>();

    // SPS/PPS cached from first IDR — needed for DESCRIBE SDP
    private byte[] cachedSps = null;
    private byte[] cachedPps = null;

    public RtspServerThread(int port) {
        this.port = port;
        setName("RtspServerThread");
        setDaemon(true);
    }

    @Override
    public void run() {
        try {
            serverSocket = new ServerSocket(port);
            serverSocket.setReuseAddress(true);
            running = true;
            Log.i(TAG, "RTSP server listening on port " + port);

            while (running) {
                try {
                    Socket client = serverSocket.accept();
                    client.setTcpNoDelay(true);
                    Log.i(TAG, "Client connected: " + client.getRemoteSocketAddress());
                    ClientSession session = new ClientSession(client);
                    clients.add(session);
                    session.start();
                } catch (SocketException e) {
                    if (running) Log.e(TAG, "Accept error", e);
                }
            }
        } catch (IOException e) {
            Log.e(TAG, "Server error", e);
        }
    }

    public void stopServer() {
        running = false;
        for (ClientSession s : clients) s.close();
        clients.clear();
        try {
            if (serverSocket != null) serverSocket.close();
        } catch (IOException ignored) {}
    }

    /** Called by encoder loop with each raw H264 output buffer */
    public void pushNalUnit(byte[] nal, long ptsUs, H264EncoderSender.FramePacket pkt) {
        extractSpsPps(nal);
        for (ClientSession s : clients) {
            if (s.isPlaying()) {
                s.sendH264Rtp(nal, ptsUs);
                s.sendPoseRtcp(pkt);
            }
        }
    }

    // ─────────────────────────────────────────────
    //  SPS / PPS extraction
    // ─────────────────────────────────────────────

    private void extractSpsPps(byte[] nal) {
        for (byte[] unit : splitNalUnits(nal)) {
            if (unit.length == 0) continue;
            int type = unit[0] & 0x1F;
            if (type == 7) cachedSps = Arrays.copyOf(unit, unit.length);
            if (type == 8) cachedPps = Arrays.copyOf(unit, unit.length);
        }
    }

    // Split a MediaCodec output buffer into individual NAL units
    static List<byte[]> splitNalUnits(byte[] data) {
        List<byte[]> units  = new ArrayList<>();
        List<Integer> starts = new ArrayList<>();

        for (int i = 0; i < data.length - 4; i++) {
            if (data[i]==0 && data[i+1]==0 && data[i+2]==0 && data[i+3]==1) {
                starts.add(i + 4);
                i += 3;
            } else if (data[i]==0 && data[i+1]==0 && data[i+2]==1) {
                starts.add(i + 3);
                i += 2;
            }
        }
        for (int s = 0; s < starts.size(); s++) {
            int from = starts.get(s);
            int to   = (s + 1 < starts.size()) ? (starts.get(s+1) - 4) : data.length;
            if (to > from) units.add(Arrays.copyOfRange(data, from, to));
        }
        // If no start codes found, treat whole buffer as one NAL
        if (units.isEmpty() && data.length > 0) units.add(data);
        return units;
    }

    // ─────────────────────────────────────────────
    //  Per-client RTSP session
    // ─────────────────────────────────────────────

    class ClientSession extends Thread {

        private final Socket       socket;
        private final BufferedReader reader;
        private final OutputStream   out;

        private volatile boolean playing = false;
        private volatile boolean alive   = true;

        private final int ssrc    = new Random().nextInt();
        private int  rtpSeq       = 0;
        private long rtpTimestamp = 0;

        ClientSession(Socket socket) throws IOException {
            this.socket = socket;
            this.reader = new BufferedReader(new InputStreamReader(socket.getInputStream()));
            this.out    = socket.getOutputStream();
            setDaemon(true);
            setName("RtspClient-" + socket.getRemoteSocketAddress());
        }

        boolean isPlaying() { return playing && alive; }

        @Override
        public void run() {
            try {
                while (alive) {
                    String requestLine = reader.readLine();
                    if (requestLine == null) break;
                    if (requestLine.isEmpty()) continue;

                    StringBuilder req = new StringBuilder(requestLine).append("\r\n");
                    String line;
                    while (!(line = reader.readLine()).isEmpty()) {
                        req.append(line).append("\r\n");
                    }
                    handleRequest(requestLine, req.toString());
                }
            } catch (Exception e) {
                if (alive) Log.d(TAG, "Client disconnected: " + e.getMessage());
            } finally {
                close();
                clients.remove(this);
            }
        }

        private void handleRequest(String requestLine, String fullRequest) throws IOException {
            String method = requestLine.split(" ")[0];
            String cseqStr = extractHeader(fullRequest, "CSeq");
            int cseq = cseqStr != null ? Integer.parseInt(cseqStr.trim()) : 0;

            Log.d(TAG, "RTSP << " + method + "  CSeq=" + cseq);

            switch (method) {

                case "OPTIONS":
                    send("RTSP/1.0 200 OK\r\n" +
                         "CSeq: " + cseq + "\r\n" +
                         "Public: OPTIONS, DESCRIBE, SETUP, PLAY, TEARDOWN\r\n\r\n");
                    break;

                case "DESCRIBE":
                    String sdp = buildSdp();
                    send("RTSP/1.0 200 OK\r\n" +
                         "CSeq: " + cseq + "\r\n" +
                         "Content-Type: application/sdp\r\n" +
                         "Content-Length: " + sdp.length() + "\r\n\r\n" +
                         sdp);
                    break;

                case "SETUP":
                    // Force TCP interleaved (channel 0=RTP, 1=RTCP) — works through WiFi/NAT
                    send("RTSP/1.0 200 OK\r\n" +
                         "CSeq: " + cseq + "\r\n" +
                         "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n" +
                         "Session: " + Integer.toHexString(ssrc) + "\r\n\r\n");
                    break;

                case "PLAY":
                    playing = true;
                    send("RTSP/1.0 200 OK\r\n" +
                         "CSeq: " + cseq + "\r\n" +
                         "Session: " + Integer.toHexString(ssrc) + "\r\n" +
                         "RTP-Info: seq=" + rtpSeq + ";rtptime=" + rtpTimestamp + "\r\n\r\n");
                    Log.i(TAG, "Client PLAY started.");
                    break;

                case "TEARDOWN":
                    playing = false;
                    send("RTSP/1.0 200 OK\r\nCSeq: " + cseq + "\r\n\r\n");
                    close();
                    break;

                default:
                    send("RTSP/1.0 405 Method Not Allowed\r\nCSeq: " + cseq + "\r\n\r\n");
            }
        }

        // ── SDP ──────────────────────────────────────

        private String buildSdp() {
            StringBuilder sdp = new StringBuilder();
            sdp.append("v=0\r\n");
            sdp.append("o=- 0 0 IN IP4 0.0.0.0\r\n");
            sdp.append("s=QuestStream\r\n");
            sdp.append("t=0 0\r\n");
            sdp.append("m=video 0 RTP/AVP 96\r\n");
            sdp.append("a=rtpmap:96 H264/90000\r\n");

            if (cachedSps != null && cachedPps != null) {
                String spsB64 = Base64.encodeToString(cachedSps, Base64.NO_WRAP);
                String ppsB64 = Base64.encodeToString(cachedPps, Base64.NO_WRAP);
                String profile = (cachedSps.length >= 4)
                        ? String.format("%02X%02X%02X",
                            cachedSps[1] & 0xFF, cachedSps[2] & 0xFF, cachedSps[3] & 0xFF)
                        : "42C01E";
                sdp.append("a=fmtp:96 packetization-mode=1;profile-level-id=")
                   .append(profile)
                   .append(";sprop-parameter-sets=")
                   .append(spsB64).append(",").append(ppsB64).append("\r\n");
            } else {
                sdp.append("a=fmtp:96 packetization-mode=1\r\n");
            }
            sdp.append("a=control:trackID=0\r\n");
            return sdp.toString();
        }

        // ── RTP ──────────────────────────────────────

        synchronized void sendH264Rtp(byte[] nal, long ptsUs) {
            try {
                List<byte[]> units = splitNalUnits(nal);
                long rtpTs = (ptsUs * 90L) / 1000L; // 90 kHz clock

                for (byte[] unit : units) {
                    if (unit.length == 0) continue;
                    if (unit.length <= MAX_RTP_PAYLOAD) {
                        sendRtpPacket(unit, rtpTs, true);
                    } else {
                        sendFuA(unit, rtpTs);
                    }
                    rtpTimestamp = rtpTs;
                }
            } catch (Exception e) {
                Log.e(TAG, "RTP send error: " + e.getMessage());
                close();
            }
        }

        private void sendRtpPacket(byte[] payload, long rtpTs, boolean marker) throws IOException {
            byte[] rtp = new byte[RTP_HEADER_SIZE + payload.length];
            rtp[0]  = (byte) 0x80;
            rtp[1]  = (byte) (marker ? (0x80 | 96) : 96);
            rtp[2]  = (byte) (rtpSeq >> 8);
            rtp[3]  = (byte)  rtpSeq;
            rtp[4]  = (byte) (rtpTs >> 24);
            rtp[5]  = (byte) (rtpTs >> 16);
            rtp[6]  = (byte) (rtpTs >> 8);
            rtp[7]  = (byte)  rtpTs;
            rtp[8]  = (byte) (ssrc >> 24);
            rtp[9]  = (byte) (ssrc >> 16);
            rtp[10] = (byte) (ssrc >> 8);
            rtp[11] = (byte)  ssrc;
            System.arraycopy(payload, 0, rtp, RTP_HEADER_SIZE, payload.length);
            rtpSeq++;
            writeInterleaved((byte) 0, rtp);
        }

        /** RFC 6184 FU-A — splits large NAL units across multiple RTP packets */
        private void sendFuA(byte[] unit, long rtpTs) throws IOException {
            int nalHeader   = unit[0] & 0xFF;
            int fuIndicator = (nalHeader & 0xE0) | 28;
            int fuHeader    = (nalHeader & 0x1F) | 0x80; // start bit set

            int offset = 1;
            while (offset < unit.length) {
                int chunkSize = Math.min(unit.length - offset, MAX_RTP_PAYLOAD - 2);
                boolean isFirst = (offset == 1);
                boolean isLast  = (offset + chunkSize >= unit.length);

                byte[] payload = new byte[2 + chunkSize];
                payload[0] = (byte) fuIndicator;
                payload[1] = (byte) ((isFirst ? 0x80 : 0) | (isLast ? 0x40 : 0) | (nalHeader & 0x1F));
                System.arraycopy(unit, offset, payload, 2, chunkSize);

                sendRtpPacket(payload, rtpTs, isLast);
                offset += chunkSize;
            }
        }

        // ── RTCP APP — pose data ──────────────────────

        synchronized void sendPoseRtcp(H264EncoderSender.FramePacket pkt) {
            try {
                String json = String.format(
                        "{\"pos\":[%.4f,%.4f,%.4f],\"rot\":[%.4f,%.4f,%.4f,%.4f]}",
                        pkt.px, pkt.py, pkt.pz,
                        pkt.rx, pkt.ry, pkt.rz, pkt.rw);
                byte[] jsonBytes = json.getBytes("UTF-8");
                int padded = (jsonBytes.length + 3) & ~3; // align to 4 bytes
                byte[] appData = new byte[padded];
                System.arraycopy(jsonBytes, 0, appData, 0, jsonBytes.length);

                // RTCP APP packet (PT=204)
                int words = 2 + (appData.length / 4);
                byte[] rtcp = new byte[8 + 4 + appData.length];
                rtcp[0] = (byte) 0x80;   // V=2
                rtcp[1] = (byte) 204;    // PT = APP
                rtcp[2] = (byte) (words >> 8);
                rtcp[3] = (byte)  words;
                rtcp[4] = (byte) (ssrc >> 24);
                rtcp[5] = (byte) (ssrc >> 16);
                rtcp[6] = (byte) (ssrc >> 8);
                rtcp[7] = (byte)  ssrc;
                rtcp[8]  = 'P'; rtcp[9]  = 'O';
                rtcp[10] = 'S'; rtcp[11] = 'E';
                System.arraycopy(appData, 0, rtcp, 12, appData.length);

                writeInterleaved((byte) 1, rtcp); // channel 1 = RTCP
            } catch (Exception e) {
                Log.d(TAG, "RTCP pose error: " + e.getMessage());
            }
        }

        // ── Interleaved TCP framing ($+channel+length) ─

        private void writeInterleaved(byte channel, byte[] data) throws IOException {
            byte[] header = {
                '$',
                channel,
                (byte)(data.length >> 8),
                (byte)(data.length)
            };
            out.write(header);
            out.write(data);
            out.flush();
        }

        // ── Helpers ───────────────────────────────────

        private String extractHeader(String request, String name) {
            for (String line : request.split("\r\n")) {
                if (line.toLowerCase().startsWith(name.toLowerCase() + ":")) {
                    return line.substring(name.length() + 1).trim();
                }
            }
            return null;
        }

        private void send(String response) throws IOException {
            Log.d(TAG, "RTSP >> " + response.split("\r\n")[0]);
            out.write(response.getBytes("UTF-8"));
            out.flush();
        }

        void close() {
            playing = false;
            alive   = false;
            try { socket.close(); } catch (IOException ignored) {}
        }
    }
}