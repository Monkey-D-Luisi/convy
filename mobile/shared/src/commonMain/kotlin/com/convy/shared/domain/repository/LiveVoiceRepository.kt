package com.convy.shared.domain.repository

import com.convy.shared.domain.model.VoiceSuggestions
import kotlinx.coroutines.flow.Flow

interface LiveVoiceRepository {
    suspend fun parse(
        listId: String,
        isTaskList: Boolean,
        chunks: Flow<ByteArray>,
        onPartial: (String) -> Unit,
    ): Result<VoiceSuggestions>
}
