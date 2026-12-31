package com.convy.shared.domain.model

data class ParsedItem(
    val title: String,
    val quantity: Int?,
    val unit: String?,
    val matchedExistingItem: String? = null,
)

sealed interface VoiceSuggestions {
    val transcription: String
}

data class VoiceParseResult(
    override val transcription: String,
    val items: List<ParsedItem>,
) : VoiceSuggestions
