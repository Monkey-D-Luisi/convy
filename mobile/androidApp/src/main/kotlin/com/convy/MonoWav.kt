package com.convy

import java.nio.ByteBuffer
import java.nio.ByteOrder

internal fun encodeMonoWav(pcm: ByteArray, length: Int, sampleRate: Int): ByteArray =
    ByteBuffer.allocate(44 + length).order(ByteOrder.LITTLE_ENDIAN).apply {
        put("RIFF".encodeToByteArray())
        putInt(36 + length)
        put("WAVEfmt ".encodeToByteArray())
        putInt(16)
        putShort(1) // PCM
        putShort(1) // mono
        putInt(sampleRate)
        putInt(sampleRate * 2)
        putShort(2)
        putShort(16)
        put("data".encodeToByteArray())
        putInt(length)
        put(pcm, 0, length)
    }.array()
