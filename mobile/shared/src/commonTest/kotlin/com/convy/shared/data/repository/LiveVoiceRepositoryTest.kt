package com.convy.shared.data.repository

import com.convy.shared.domain.model.TaskPriority
import com.convy.shared.domain.model.TaskVoiceParseResult
import com.convy.shared.domain.model.VoiceParseResult
import io.ktor.websocket.Frame
import io.ktor.websocket.readBytes
import io.ktor.websocket.readText
import kotlinx.coroutines.async
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.Json
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertIs
import kotlin.test.assertTrue

class LiveVoiceRepositoryTest {
    private val pcm = Channel<ByteArray>(4)
    private val incoming = Channel<Frame>(4)
    private val outgoing = Channel<Frame>(4)
    private val partials = mutableListOf<String>()

    private suspend fun exchange(tasks: Boolean = false) =
        exchangeLiveVoice(Json, pcm.receiveAsFlow(), incoming, outgoing, tasks) { partials.add(it) }

    @Test
    fun `chunks keep order and a single commit is followed by the parsed item response`() = runTest {
        val result = async { exchange() }
        pcm.send(byteArrayOf(1, 2))
        assertContentEquals(byteArrayOf(1, 2), assertIs<Frame.Binary>(outgoing.receive()).readBytes())
        incoming.send(Frame.Text("""{"type":"partial","text":"Milk"}"""))
        pcm.send(byteArrayOf(3, 4))
        pcm.close()
        assertContentEquals(byteArrayOf(3, 4), assertIs<Frame.Binary>(outgoing.receive()).readBytes())
        assertEquals("""{"type":"commit"}""", assertIs<Frame.Text>(outgoing.receive()).readText())
        incoming.send(Frame.Text(
            """{"type":"final","data":{"transcription":"Milk","items":[{"title":"Milk","quantity":2,"unit":"L"}]}}""",
        ))
        val parsed = assertIs<VoiceParseResult>(result.await())
        assertEquals(listOf("Milk"), partials)
        assertEquals(2, parsed.items.single().quantity)
        assertTrue(outgoing.tryReceive().isFailure)
    }

    @Test
    fun `task responses reuse the task DTO mapping`() = runTest {
        val result = async { exchange(tasks = true) }
        pcm.send(byteArrayOf(1, 2))
        pcm.close()
        assertIs<Frame.Binary>(outgoing.receive())
        assertIs<Frame.Text>(outgoing.receive())
        incoming.send(Frame.Text(
            """{"type":"final","data":{"transcription":"Call","tasks":[{"title":"Call","priority":"High"}]}}""",
        ))
        assertEquals(TaskPriority.High, assertIs<TaskVoiceParseResult>(result.await()).tasks.single().priority)
    }

    @Test
    fun `cancelling capture never commits`() = runTest {
        val result = async { exchange() }
        pcm.send(byteArrayOf(1, 2))
        assertIs<Frame.Binary>(outgoing.receive())
        result.cancelAndJoin()
        assertTrue(outgoing.tryReceive().isFailure)
    }

    @Test
    fun `remote errors abort capture without commit`() = runTest {
        incoming.send(Frame.Text("""{"type":"error"}"""))
        assertFailsWith<IllegalStateException> { exchange() }
        assertTrue(outgoing.tryReceive().isFailure)
    }

    @Test
    fun `oversized responses are rejected before parsing`() = runTest {
        incoming.send(Frame.Text("a".repeat(256 * 1024 + 1)))
        assertFailsWith<IllegalStateException> { exchange() }
        assertTrue(partials.isEmpty())
    }

    @Test
    fun `early final cannot promote a truncated recording`() = runTest {
        incoming.send(Frame.Text("""{"type":"final","data":{"transcription":"Milk","items":[]}}"""))
        assertFailsWith<IllegalStateException> { exchange() }
        assertTrue(outgoing.tryReceive().isFailure)
    }
}
