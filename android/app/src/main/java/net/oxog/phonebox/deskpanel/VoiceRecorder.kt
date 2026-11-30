package net.oxog.phonebox.deskpanel

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.util.Base64
import java.io.ByteArrayOutputStream
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Raw microphone capture for the panel's DSH voice widget: 16 kHz mono PCM16, at most [MAX_MS]
 * long, packed into a little-endian WAV and returned base64-encoded by [stop]. The panel's
 * WebView origin is file:// (not a secure context), so getUserMedia is unavailable and the
 * app records natively instead; the computer's speech-to-text does the transcription.
 */
class VoiceRecorder {
    companion object {
        const val RATE = 16_000
        const val MAX_MS = 30_000
        private const val CHANNEL = AudioFormat.CHANNEL_IN_MONO
        private const val ENCODING = AudioFormat.ENCODING_PCM_16BIT
    }

    private var thread: Thread? = null
    private var recorder: AudioRecord? = null
    private val pcm = ByteArrayOutputStream()
    private val running = AtomicBoolean(false)
    private val lock = Any()

    val isRecording: Boolean get() = running.get()

    /** Starts capture; false when the microphone could not be opened or a recording runs. */
    @SuppressLint("MissingPermission") // the caller checks RECORD_AUDIO first
    fun start(): Boolean {
        if (running.get()) return false
        val minBuf = AudioRecord.getMinBufferSize(RATE, CHANNEL, ENCODING)
        if (minBuf <= 0) return false
        val record = try {
            AudioRecord(MediaRecorder.AudioSource.MIC, RATE, CHANNEL, ENCODING, maxOf(minBuf, 8192))
        } catch (_: Exception) { return false }
        if (record.state != AudioRecord.STATE_INITIALIZED) { record.release(); return false }
        synchronized(lock) { pcm.reset() }
        recorder = record
        running.set(true)
        record.startRecording()
        thread = Thread {
            val buf = ShortArray(2048)
            val deadline = System.currentTimeMillis() + MAX_MS
            try {
                while (running.get() && System.currentTimeMillis() < deadline) {
                    val n = record.read(buf, 0, buf.size)
                    if (n <= 0) continue
                    synchronized(lock) {
                        for (i in 0 until n) {
                            val v = buf[i]
                            pcm.write(byteArrayOf((v.toInt() and 0xFF).toByte(), ((v.toInt() shr 8) and 0xFF).toByte()))
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                running.set(false)
                try { if (record.recordingState == AudioRecord.RECORDSTATE_RECORDING) record.stop() } catch (_: Exception) {}
            }
        }.also { it.start() }
        return true
    }

    /** Stops capture and returns the WAV base64-encoded, "" when nothing usable was heard. */
    fun stop(): String {
        running.set(false)
        thread?.let { try { it.join(2000) } catch (_: InterruptedException) {} }
        thread = null
        recorder?.release()
        recorder = null
        val data: ByteArray
        synchronized(lock) { data = pcm.toByteArray(); pcm.reset() }
        if (data.size < RATE / 5) return "" // under a fifth of a second: nothing was said
        val wav = ByteArrayOutputStream(44 + data.size)
        fun le16(v: Int) = wav.write(byteArrayOf((v and 0xFF).toByte(), ((v shr 8) and 0xFF).toByte()))
        fun le32(v: Int) = wav.write(byteArrayOf((v and 0xFF).toByte(), ((v shr 8) and 0xFF).toByte(), ((v shr 16) and 0xFF).toByte(), ((v shr 24) and 0xFF).toByte()))
        wav.write("RIFF".toByteArray()); le32(36 + data.size); wav.write("WAVE".toByteArray())
        wav.write("fmt ".toByteArray()); le32(16); le16(1); le16(1)
        le32(RATE); le32(RATE * 2); le16(2); le16(16)
        wav.write("data".toByteArray()); le32(data.size)
        wav.write(data)
        return Base64.encodeToString(wav.toByteArray(), Base64.NO_WRAP)
    }
}
