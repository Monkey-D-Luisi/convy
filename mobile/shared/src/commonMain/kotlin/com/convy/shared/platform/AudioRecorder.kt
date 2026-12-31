package com.convy.shared.platform

import kotlinx.coroutines.Deferred

interface AudioRecorder {
    // Only 24 kHz mono PCM16 can go on the wire. Always retain a complete WAV for fallback.
    suspend fun record(stop: Deferred<Unit>, onPcm: (ByteArray) -> Unit): VoiceRecording

    companion object {
        const val LIVE_SAMPLE_RATE = 24_000
        const val MAX_SECONDS = 30
    }
}

data class VoiceRecording(
    val wav: ByteArray,
    val durationMillis: Long,
    val canStream: Boolean,
)
