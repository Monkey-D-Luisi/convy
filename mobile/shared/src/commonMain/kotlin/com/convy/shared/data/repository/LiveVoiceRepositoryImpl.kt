package com.convy.shared.data.repository

import com.convy.shared.config.ApiConfig
import com.convy.shared.data.remote.dto.LiveVoiceEventDto
import com.convy.shared.data.remote.dto.TaskVoiceParseResponseDto
import com.convy.shared.data.remote.dto.VoiceParseResponseDto
import com.convy.shared.data.remote.toDomain
import com.convy.shared.domain.model.VoiceSuggestions
import com.convy.shared.domain.repository.LiveVoiceRepository
import io.ktor.client.HttpClient
import io.ktor.client.plugins.retry
import io.ktor.client.plugins.websocket.webSocket
import io.ktor.client.request.parameter
import io.ktor.client.request.url
import io.ktor.http.URLProtocol
import io.ktor.http.path
import io.ktor.websocket.Frame
import io.ktor.websocket.readText
import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.channels.SendChannel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.launch
import kotlinx.datetime.Clock
import kotlinx.datetime.TimeZone
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.decodeFromJsonElement

class LiveVoiceRepositoryImpl(
    private val client: HttpClient,
    private val api: ApiConfig,
    private val json: Json,
) : LiveVoiceRepository {
    override suspend fun parse(
        listId: String,
        isTaskList: Boolean,
        chunks: Flow<ByteArray>,
        onPartial: (String) -> Unit,
    ): Result<VoiceSuggestions> = cancellableRunCatching {
        var result: VoiceSuggestions? = null
        client.webSocket(request = {
            retry { noRetry() }
            url {
                protocol = if (api.protocol == "https") URLProtocol.WSS else URLProtocol.WS
                host = api.host
                port = api.port
                path("api", "v1", "lists", listId, if (isTaskList) "tasks" else "items", "parse-voice", "live")
            }
            if (isTaskList) {
                parameter("timeZoneId", TimeZone.currentSystemDefault().id)
                parameter("now", Clock.System.now().toString())
            }
        }) {
            result = exchangeLiveVoice(json, chunks, incoming, outgoing, isTaskList, onPartial)
        }
        checkNotNull(result)
    }
}

internal suspend fun exchangeLiveVoice(
    json: Json,
    chunks: Flow<ByteArray>,
    incoming: ReceiveChannel<Frame>,
    outgoing: SendChannel<Frame>,
    isTaskList: Boolean,
    onPartial: (String) -> Unit,
): VoiceSuggestions = coroutineScope {
    val sender = launch {
        chunks.collect { outgoing.send(Frame.Binary(true, it)) }
        ensureActive()
        outgoing.send(Frame.Text("""{"type":"commit"}"""))
    }
    try {
        for (frame in incoming) {
            if (frame !is Frame.Text) continue
            check(frame.data.size <= 256 * 1024) { "Voice response exceeds the frame limit" }
            val event = json.decodeFromString<LiveVoiceEventDto>(frame.readText())
            when (event.type) {
                "partial" -> event.text?.let(onPartial)
                "final" -> {
                    check(sender.isCompleted && !sender.isCancelled)
                    val data = checkNotNull(event.data)
                    return@coroutineScope if (isTaskList) {
                        json.decodeFromJsonElement<TaskVoiceParseResponseDto>(data).toDomain()
                    } else {
                        json.decodeFromJsonElement<VoiceParseResponseDto>(data).toDomain()
                    }
                }
                "error" -> error("Live voice processing failed")
            }
        }
        error("Voice socket closed before the final result")
    } finally {
        sender.cancel()
    }
}
