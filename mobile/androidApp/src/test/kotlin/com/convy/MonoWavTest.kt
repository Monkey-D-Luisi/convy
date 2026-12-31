package com.convy

import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals

class MonoWavTest {
    @Test
    fun `fallback contains the exact samples and selected rate without padding`() {
        val samples = byteArrayOf(1, 2, 3, 4)
        for (rate in listOf(24_000, 44_100, 16_000)) {
            val wav = encodeMonoWav(samples.copyOf(256), samples.size, rate)
            val header = ByteBuffer.wrap(wav).order(ByteOrder.LITTLE_ENDIAN)
            assertEquals("RIFF", wav.decodeToString(0, 4))
            assertEquals(wav.size - 8, header.getInt(4))
            assertEquals("WAVEfmt ", wav.decodeToString(8, 16))
            assertEquals(1, header.getShort(20).toInt())
            assertEquals(1, header.getShort(22).toInt())
            assertEquals(rate, header.getInt(24))
            assertEquals(rate * 2, header.getInt(28))
            assertEquals(16, header.getShort(34).toInt())
            assertEquals("data", wav.decodeToString(36, 40))
            assertEquals(samples.size, header.getInt(40))
            assertContentEquals(samples, wav.copyOfRange(44, wav.size))
        }
    }
}
