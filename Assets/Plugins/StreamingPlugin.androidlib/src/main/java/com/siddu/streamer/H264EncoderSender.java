package com.siddu.streamer;


import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.util.Log;


import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.concurrent.ArrayBlockingQueue;


public class H264EncoderSender {
    private static final String TAG = "H264EncoderSender";
    private static final String MIME_TYPE = "video/avc";
    private static final long TIMEOUT_US = 10000;


    private static int width, height, frameRate, bitrate;
    private static long frameIndex = 0;


    private static MediaCodec encoder;
    private static MediaCodec.BufferInfo bufferInfo;
    private static volatile boolean ready = false;


    private static RtspServerThread rtspServerThread;


    private static final ArrayBlockingQueue<FramePacket> frameQueue = new ArrayBlockingQueue<>(5);


    static class FramePacket {
        byte[] nv12;
        float px, py, pz, rx, ry, rz, rw;
        long ptsUs;
    }


    // ─────────────────────────────────────────────
    //  Public API — called from Unity via JNI
    // ─────────────────────────────────────────────


    public static void initialize(int w, int h, String host, int port, int br, int fps) {
        close();


        width     = w;
        height    = h;
        frameRate = fps;
        bitrate   = br;
        frameIndex = 0;
        ready = false;


        new Thread(() -> {
            try {
                setupEncoder();
                rtspServerThread = new RtspServerThread(port);
                rtspServerThread.start();
                ready = true;
                Log.i(TAG, "RTSP server ready on port " + port);
                encoderLoop();
            } catch (Exception e) {
                Log.e(TAG, "Init failed", e);
                close();
            }
        }, "EncoderThread").start();
    }


    public static boolean isReady() {
        return ready;
    }


    public static void sendFrameWithPose(byte[] rgbFrame,
                                          float px, float py, float pz,
                                          float rx, float ry, float rz, float rw) {
        if (!ready) return;


        if (rgbFrame == null || rgbFrame.length == 0) return; // heartbeat only


        byte[] nv12 = rgbToNV12(rgbFrame);
        frameIndex++;


        FramePacket pkt = new FramePacket();
        pkt.nv12  = nv12;
        pkt.px = px; pkt.py = py; pkt.pz = pz;
        pkt.rx = rx; pkt.ry = ry; pkt.rz = rz; pkt.rw = rw;
        pkt.ptsUs = (frameIndex * 1_000_000L) / frameRate;


        frameQueue.offer(pkt); // drop frame if queue full (encoder behind)
    }


    public static void close() {
        ready = false;
        frameQueue.clear();


        if (rtspServerThread != null) {
            rtspServerThread.stopServer();
            rtspServerThread = null;
        }
        try {
            if (encoder != null) {
                encoder.stop();
                encoder.release();
                encoder = null;
            }
        } catch (Exception ignored) {}
    }


    // ─────────────────────────────────────────────
    //  Encoder setup
    // ─────────────────────────────────────────────


    private static void setupEncoder() throws IOException {
        encoder = MediaCodec.createEncoderByType(MIME_TYPE);
        MediaFormat fmt = MediaFormat.createVideoFormat(MIME_TYPE, width, height);
        fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT,
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible);
        fmt.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
        fmt.setInteger(MediaFormat.KEY_FRAME_RATE, frameRate);
        fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1);
        encoder.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
        encoder.start();
        bufferInfo = new MediaCodec.BufferInfo();
        Log.i(TAG, "MediaCodec encoder started.");
    }


    // ─────────────────────────────────────────────
    //  Encoder loop — runs on background thread
    // ─────────────────────────────────────────────


    private static void encoderLoop() {
        while (ready) {
            try {
                FramePacket pkt = frameQueue.poll(100, java.util.concurrent.TimeUnit.MILLISECONDS);
                if (pkt == null) continue;


                // Feed into encoder
                int inputIdx = encoder.dequeueInputBuffer(TIMEOUT_US);
                if (inputIdx >= 0) {
                    ByteBuffer inBuf = encoder.getInputBuffer(inputIdx);
                    if (inBuf != null) {
                        inBuf.clear();
                        inBuf.put(pkt.nv12);
                    }
                    encoder.queueInputBuffer(inputIdx, 0, pkt.nv12.length, pkt.ptsUs, 0);
                }


                // Pull encoded NAL units → push to RTSP server
                while (true) {
                    int outIdx = encoder.dequeueOutputBuffer(bufferInfo, TIMEOUT_US);
                    if (outIdx < 0) break;


                    ByteBuffer outBuf = encoder.getOutputBuffer(outIdx);
                    if (outBuf != null && bufferInfo.size > 0) {
                        byte[] h264 = new byte[bufferInfo.size];
                        outBuf.get(h264);


                        if (rtspServerThread != null) {
                            rtspServerThread.pushNalUnit(h264, bufferInfo.presentationTimeUs, pkt);
                        }
                    }
                    encoder.releaseOutputBuffer(outIdx, false);
                }


            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                break;
            } catch (Exception e) {
                Log.e(TAG, "Encoder loop error", e);
            }
        }
    }


    // ─────────────────────────────────────────────
    //  RGB24 → NV12 color conversion
    // ─────────────────────────────────────────────


    private static byte[] rgbToNV12(byte[] rgb) {
        int frameSize = width * height;
        byte[] nv12 = new byte[frameSize * 3 / 2];
        int yIdx = 0, uvIdx = frameSize, idx = 0;
        for (int j = 0; j < height; j++) {
            for (int i = 0; i < width; i++) {
                int r = rgb[idx]     & 0xff;
                int g = rgb[idx + 1] & 0xff;
                int b = rgb[idx + 2] & 0xff;
                int y = ((66*r + 129*g + 25*b  + 128) >> 8) + 16;
                int u = ((-38*r - 74*g + 112*b + 128) >> 8) + 128;
                int v = ((112*r - 94*g - 18*b  + 128) >> 8) + 128;
                nv12[yIdx++] = (byte) Math.max(0, Math.min(255, y));
                if (j % 2 == 0 && i % 2 == 0) {
                    nv12[uvIdx++] = (byte) Math.max(0, Math.min(255, u));
                    nv12[uvIdx++] = (byte) Math.max(0, Math.min(255, v));
                }
                idx += 3;
            }
        }
        return nv12;
    }
}
