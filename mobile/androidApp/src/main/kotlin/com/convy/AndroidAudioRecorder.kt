package com.convy

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.SystemClock
import com.convy.shared.platform.AudioRecorder
import com.convy.shared.platform.VoiceRecording
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext

class AndroidAudioRecorder : AudioRecorder {
    override suspend fun record(
        stop: Deferred<Unit>,
        onPcm: (ByteArray) -> Unit,
    ): VoiceRecording = withContext(Dispatchers.IO) {
        val microphone = openMicrophone()
        try {
            val sampleRate = microphone.sampleRate
            val canStream = sampleRate == AudioRecorder.LIVE_SAMPLE_RATE
            val bytesPerSecond = sampleRate * 2
            val pcm = ByteArray(bytesPerSecond * AudioRecorder.MAX_SECONDS)
            val chunkBytes = bytesPerSecond / 10
            var length = 0
            var sent = 0
            val deadline = SystemClock.elapsedRealtime() + AudioRecorder.MAX_SECONDS * 1000L
            while (length < pcm.size) {
                ensureActive()
                val remaining = minOf(chunkBytes - (length - sent), pcm.size - length)
                val count = microphone.read(pcm, length, remaining, AudioRecord.READ_NON_BLOCKING)
                check(count >= 0) { "Audio capture failed" }
                length += count
                if (length - sent == chunkBytes) {
                    if (canStream) onPcm(pcm.copyOfRange(sent, length))
                    sent = length
                }
                if (stop.isCompleted || SystemClock.elapsedRealtime() >= deadline) break
                if (count == 0) delay(10)
            }
            if (canStream && length > sent) onPcm(pcm.copyOfRange(sent, length))
            VoiceRecording(
                wav = encodeMonoWav(pcm, length, sampleRate),
                durationMillis = length * 1000L / bytesPerSecond,
                canStream = canStream,
            )
        } finally {
            microphone.release()
        }
    }

    @SuppressLint("MissingPermission")
    private fun openMicrophone(): AudioRecord {
        val channel = AudioFormat.CHANNEL_IN_MONO
        val format = AudioFormat.ENCODING_PCM_16BIT
        for (rate in listOf(AudioRecorder.LIVE_SAMPLE_RATE, 44_100, 16_000)) {
            val minimum = AudioRecord.getMinBufferSize(rate, channel, format)
            if (minimum <= 0) continue
            val microphone = try {
                AudioRecord(MediaRecorder.AudioSource.MIC, rate, channel, format, maxOf(minimum, rate))
            } catch (_: IllegalArgumentException) {
                continue
            }
            try {
                if (microphone.state == AudioRecord.STATE_INITIALIZED) {
                    microphone.startRecording()
                    if (microphone.recordingState == AudioRecord.RECORDSTATE_RECORDING) return microphone
                }
            } catch (_: IllegalStateException) {
                // Some devices advertise the rate but reject it when starting capture.
            } catch (error: SecurityException) {
                microphone.release()
                throw error
            }
            microphone.release()
        }
        error("Unable to start microphone")
    }
}
