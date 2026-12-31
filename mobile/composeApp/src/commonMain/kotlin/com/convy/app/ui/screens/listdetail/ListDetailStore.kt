package com.convy.app.ui.screens.listdetail

import com.convy.app.generated.resources.*
import com.convy.app.ui.mvi.MviStore
import com.convy.app.util.UiText
import com.convy.shared.data.offline.OfflineActionQueue
import com.convy.shared.data.remote.ConnectionState
import com.convy.shared.data.remote.HouseholdEvent
import com.convy.shared.data.remote.HouseholdRealtimeService
import com.convy.shared.data.remote.SignalRClient
import com.convy.shared.domain.repository.AuthRepository
import com.convy.shared.platform.AudioRecorder
import com.convy.shared.platform.NetworkMonitor
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.datetime.Clock
import org.jetbrains.compose.resources.StringResource

class ListDetailStore(
    private val householdId: String,
    private val listId: String,
    private val listName: String,
    private val listType: String,
    private val entryActions: ListDetailEntryActions,
    private val voiceCoordinator: ListDetailVoiceCoordinator,
    private val realtimeService: HouseholdRealtimeService,
    private val audioRecorder: AudioRecorder,
    private val networkMonitor: NetworkMonitor,
    private val offlineQueue: OfflineActionQueue,
    private val signalRClient: SignalRClient,
    private val authRepository: AuthRepository,
) : MviStore() {
    private val isTaskList = listType.equals("Tasks", ignoreCase = true)
    private var recordingStop: CompletableDeferred<Unit>? = null
    private var voiceJob: Job? = null
    private var nextOperationId = 1L
    private val operations = mutableMapOf<Long, EntryOperation>()
    private val redoOperations = mutableMapOf<Long, EntryOperation>()

    private val _state = MutableStateFlow(
        ListDetailState(
            listId = listId,
            householdId = householdId,
            listName = listName,
            listType = listType,
        ),
    )
    val state: StateFlow<ListDetailState> = _state.asStateFlow()

    private val _sideEffects = MutableSharedFlow<ListDetailSideEffect>()
    val sideEffects: SharedFlow<ListDetailSideEffect> = _sideEffects.asSharedFlow()

    init {
        loadItems()
        observeRealtimeEvents()
        observePendingSyncCount()
        observeReconnection()
    }

    fun processIntent(intent: ListDetailIntent) {
        when (intent) {
            is ListDetailIntent.Refresh -> loadItems()
            is ListDetailIntent.ToggleItem -> toggleItem(intent.itemId, intent.isCompleted)
            is ListDetailIntent.OpenItem -> scope.launch {
                if (isTaskList) {
                    _sideEffects.emit(ListDetailSideEffect.NavigateToEditTask(householdId, listId, intent.itemId))
                } else {
                    _sideEffects.emit(ListDetailSideEffect.NavigateToEditItem(householdId, listId, intent.itemId))
                }
            }
            is ListDetailIntent.AddItem -> scope.launch {
                if (isTaskList) {
                    _sideEffects.emit(ListDetailSideEffect.NavigateToCreateTask(householdId, listId))
                } else {
                    _sideEffects.emit(ListDetailSideEffect.NavigateToCreateItem(householdId, listId))
                }
            }
            is ListDetailIntent.ToggleCompletedVisibility -> _state.update {
                it.copy(showCompleted = !it.showCompleted)
            }
            is ListDetailIntent.NavigateBack -> navigateBack()
            is ListDetailIntent.RequestDeleteItem -> requestDeleteItem(intent.itemId)
            is ListDetailIntent.DeleteItem -> deleteItem(intent.itemId)
            is ListDetailIntent.UndoOperation -> undoOperation(intent.operationId)
            is ListDetailIntent.RedoOperation -> redoOperation(intent.operationId)
            is ListDetailIntent.CommitPendingDelete -> commitPendingDelete(intent.operationId)
            is ListDetailIntent.UpdateSearchQuery -> _state.update { it.copy(searchQuery = intent.query) }
            is ListDetailIntent.ToggleSearch -> _state.update {
                if (it.isSearching) it.copy(isSearching = false, searchQuery = "") else it.copy(isSearching = true)
            }
            is ListDetailIntent.SetFilter -> {
                _state.update { it.copy(activeFilter = intent.filter) }
                loadItems(forceFullLoading = true)
            }
            is ListDetailIntent.ToggleShoppingMode -> {
                cancelRecording()
                var shouldReloadItems = false
                _state.update {
                    val transition = it.toggleShoppingMode()
                    shouldReloadItems = transition.shouldReloadItems
                    transition.state
                }
                if (shouldReloadItems) {
                    loadItems(forceFullLoading = true)
                }
            }
            is ListDetailIntent.StartRecording -> startRecording()
            is ListDetailIntent.StopRecording -> recordingStop?.complete(Unit)
            is ListDetailIntent.CancelRecording -> cancelRecording()
            is ListDetailIntent.VoicePermissionDenied -> scope.launch {
                _sideEffects.emit(resourceError(Res.string.detail_voice_permission_required))
            }
            is ListDetailIntent.DismissVoiceSheet -> _state.update {
                it.copy(
                    showVoiceSheet = false,
                    parsedVoiceItems = emptyList(),
                    parsedVoiceTasks = emptyList(),
                    voiceTranscription = "",
                )
            }
            is ListDetailIntent.ToggleVoiceItem -> _state.update { state ->
                if (isTaskList) {
                    state.copy(parsedVoiceTasks = state.parsedVoiceTasks.toggleTaskSelectionAt(intent.index))
                } else {
                    state.copy(parsedVoiceItems = state.parsedVoiceItems.toggleSelectionAt(intent.index))
                }
            }
            is ListDetailIntent.ConfirmVoiceItems -> confirmVoiceItems()
        }
    }

    fun loadItems(forceFullLoading: Boolean = false) {
        _state.update {
            it.copy(
                isLoading = forceFullLoading || !it.hasEntries,
                error = null,
                completionExitEntryIds = emptySet(),
            )
        }
        scope.launch {
            val filter = _state.value.activeFilter
            val status = when (filter) {
                "Pending" -> "Pending"
                "Completed" -> "Completed"
                else -> null
            }
            val createdBy: String? = null

            val result = entryActions.load(isTaskList, listId, status, createdBy)

            result.fold(
                onSuccess = { entries ->
                    _state.update {
                        it.copy(
                            pendingEntries = entries.filter { entry -> !entry.isCompleted }.sortedByPendingEvent(),
                            completedEntries = entries.filter { entry -> entry.isCompleted },
                            isLoading = false,
                        )
                    }
                },
                onFailure = { error ->
                    val fallback = if (isTaskList) Res.string.detail_task_load_failed else Res.string.detail_load_failed
                    _state.update { it.copy(isLoading = false, error = UiText.fromError(error.message, fallback)) }
                },
            )
        }
    }

    private fun toggleItem(itemId: String, isCurrentlyCompleted: Boolean) {
        val entry = findEntry(itemId) ?: return
        val operation = EntryOperation.Completion(
            id = nextOperationId++,
            entry = entry,
            fromCompleted = isCurrentlyCompleted,
            toCompleted = !isCurrentlyCompleted,
        )
        operations[operation.id] = operation

        scope.launch {
            applyOptimisticCompletionState(itemId, !isCurrentlyCompleted, animateCompletion = !isCurrentlyCompleted)
            setRemoteCompletion(itemId, !isCurrentlyCompleted).onFailure { error ->
                operations.remove(operation.id)
                _state.update { it.copy(completionExitEntryIds = it.completionExitEntryIds - itemId) }
                removeEntry(itemId)
                restoreEntry(operation.entry, isCurrentlyCompleted)
                _sideEffects.emit(repositoryError(error.message, updateFailureResource()))
                return@launch
            }

            if (!isCurrentlyCompleted) {
                delay(COMPLETION_EXIT_DELAY_MS)
                moveCompletionExitToCompleted(itemId)
            }
        }

        scope.launch {
            _sideEffects.emit(
                ListDetailSideEffect.ShowUndo(
                    operationId = operation.id,
                    message = completionMessage(!isCurrentlyCompleted),
                    isPendingDelete = false,
                ),
            )
        }
    }

    private fun requestDeleteItem(itemId: String) {
        val entry = findEntry(itemId) ?: return
        scope.launch {
            _sideEffects.emit(
                ListDetailSideEffect.ShowDeleteConfirmation(
                    itemId = itemId,
                    message = UiText.StringResourceText(Res.string.detail_delete_confirm, listOf(entry.title)),
                ),
            )
        }
    }

    private fun deleteItem(itemId: String) {
        val entry = findEntry(itemId) ?: return
        val operation = EntryOperation.PendingDelete(
            id = nextOperationId++,
            entry = entry,
            wasCompleted = entry.isCompleted,
        )
        operations[operation.id] = operation
        removeEntry(itemId)

        scope.launch {
            _sideEffects.emit(
                ListDetailSideEffect.ShowUndo(
                    operationId = operation.id,
                    message = deleteMessage(),
                    isPendingDelete = true,
                ),
            )
        }
    }

    private fun undoOperation(operationId: Long) {
        val operation = operations.remove(operationId) ?: return
        when (operation) {
            is EntryOperation.Completion -> {
                redoOperations[operation.id] = operation
                scope.launch {
                    applyOptimisticCompletionState(operation.entry.id, operation.fromCompleted, animateCompletion = false)
                    setRemoteCompletion(operation.entry.id, operation.fromCompleted).onFailure { error ->
                        _sideEffects.emit(repositoryError(error.message, updateFailureResource()))
                    }
                    _sideEffects.emit(ListDetailSideEffect.ShowRedo(operation.id, completionMessage(operation.toCompleted)))
                }
            }
            is EntryOperation.PendingDelete -> {
                restoreEntry(operation.entry, operation.wasCompleted)
                redoOperations[operation.id] = operation
                scope.launch {
                    _sideEffects.emit(ListDetailSideEffect.ShowRedo(operation.id, deleteMessage()))
                }
            }
        }
    }

    private fun redoOperation(operationId: Long) {
        val operation = redoOperations.remove(operationId) ?: return
        operations[operation.id] = operation
        when (operation) {
            is EntryOperation.Completion -> {
                scope.launch {
                    applyOptimisticCompletionState(operation.entry.id, operation.toCompleted, animateCompletion = operation.toCompleted)
                    setRemoteCompletion(operation.entry.id, operation.toCompleted).onFailure { error ->
                        _sideEffects.emit(repositoryError(error.message, updateFailureResource()))
                        return@launch
                    }
                    if (operation.toCompleted) {
                        delay(COMPLETION_EXIT_DELAY_MS)
                        moveCompletionExitToCompleted(operation.entry.id)
                    }
                    _sideEffects.emit(
                        ListDetailSideEffect.ShowUndo(operation.id, completionMessage(operation.toCompleted), isPendingDelete = false),
                    )
                }
            }
            is EntryOperation.PendingDelete -> {
                removeEntry(operation.entry.id)
                scope.launch {
                    _sideEffects.emit(ListDetailSideEffect.ShowUndo(operation.id, deleteMessage(), isPendingDelete = true))
                }
            }
        }
    }

    private fun commitPendingDelete(operationId: Long) {
        val operation = operations.remove(operationId) as? EntryOperation.PendingDelete ?: return
        scope.launch {
            commitPendingDelete(operation)
        }
    }

    private fun navigateBack() {
        cancelRecording()
        scope.launch {
            if (commitPendingDeletes()) {
                _sideEffects.emit(ListDetailSideEffect.NavigateBack)
            }
        }
    }

    private suspend fun commitPendingDeletes(): Boolean {
        val pendingDeletes = operations.values.filterIsInstance<EntryOperation.PendingDelete>()
        if (pendingDeletes.isEmpty()) {
            return true
        }

        var allCommitted = true
        pendingDeletes.forEach { operation ->
            operations.remove(operation.id)
            allCommitted = commitPendingDelete(operation) && allCommitted
        }
        return allCommitted
    }

    private suspend fun commitPendingDelete(operation: EntryOperation.PendingDelete): Boolean =
        deleteRemote(operation.entry.id).fold(
            onSuccess = { true },
            onFailure = { error ->
                restoreEntry(operation.entry, operation.wasCompleted)
                _sideEffects.emit(repositoryError(error.message, deleteFailureResource()))
                false
            },
        )

    private suspend fun applyOptimisticCompletionState(itemId: String, completed: Boolean, animateCompletion: Boolean) {
        val currentUserName = authRepository.getCurrentUser()?.displayName
        val changedAt = Clock.System.now().toString()
        _state.update {
            it.applyCompletionState(
                itemId,
                completed,
                animateCompletion,
                completedByName = if (completed) currentUserName else null,
                completedAt = if (completed) changedAt else null,
                returnedToPendingByName = if (!completed && !isTaskList) currentUserName else null,
                returnedToPendingAt = if (!completed && !isTaskList) changedAt else null,
            )
        }
    }

    private fun moveCompletionExitToCompleted(itemId: String) {
        _state.update { current ->
            if (itemId !in current.completionExitEntryIds) {
                return@update current
            }
            val entry = current.pendingEntries.find { it.id == itemId } ?: return@update current.copy(
                completionExitEntryIds = current.completionExitEntryIds - itemId,
            )
            current.copy(
                pendingEntries = current.pendingEntries.filter { it.id != itemId },
                completedEntries = listOf(entry.copy(isCompleted = true)) + current.completedEntries.filter { it.id != itemId },
                completionExitEntryIds = current.completionExitEntryIds - itemId,
            )
        }
    }

    private fun removeEntry(itemId: String) {
        _state.update { current ->
            current.copy(
                pendingEntries = current.pendingEntries.filter { it.id != itemId },
                completedEntries = current.completedEntries.filter { it.id != itemId },
                completionExitEntryIds = current.completionExitEntryIds - itemId,
            )
        }
    }

    private fun restoreEntry(entry: ListEntryUi, completed: Boolean) {
        _state.update { current ->
            val restored = entry.copy(isCompleted = completed)
            if (completed) {
                current.copy(completedEntries = listOf(restored) + current.completedEntries.filter { it.id != entry.id })
            } else {
                current.copy(pendingEntries = current.pendingEntries + restored)
            }
        }
    }

    private fun findEntry(itemId: String): ListEntryUi? {
        val current = _state.value
        return current.pendingEntries.find { it.id == itemId } ?: current.completedEntries.find { it.id == itemId }
    }

    private suspend fun setRemoteCompletion(itemId: String, completed: Boolean): Result<Unit> =
        entryActions.setCompletion(isTaskList, listId, itemId, completed)

    private suspend fun deleteRemote(itemId: String): Result<Unit> =
        entryActions.delete(isTaskList, listId, itemId)

    private fun startRecording() {
        if (!scope.isActive || recordingStop != null || state.value.showVoiceSheet) return
        if (!networkMonitor.isCurrentlyOnline()) {
            scope.launch { _sideEffects.emit(resourceError(Res.string.detail_no_connection)) }
            return
        }

        val stop = CompletableDeferred<Unit>()
        recordingStop = stop
        _state.update { it.copy(isRecording = true, voiceTranscription = "") }
        voiceJob = scope.launch {
            try {
                recordAndParse(stop)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                _sideEffects.emit(resourceError(Res.string.detail_recording_failed))
            } finally {
                if (recordingStop === stop) resetRecording()
            }
        }
    }

    private suspend fun recordAndParse(stop: CompletableDeferred<Unit>): Unit = coroutineScope {
        // Never block the microphone on a slow socket. A gap invalidates the entire live attempt.
        val chunks = Channel<ByteArray>(capacity = 32)
        val live = async(start = CoroutineStart.LAZY) {
            try {
                voiceCoordinator.parseLive(isTaskList, listId, chunks.receiveAsFlow()) { partial ->
                    if (isActive && recordingStop === stop) {
                        _state.update { it.copy(voiceTranscription = partial) }
                    }
                }.getOrNull()
            } finally {
                chunks.cancel()
            }
        }
        try {
            val recording = audioRecorder.record(stop) { chunk ->
                if (chunks.trySend(chunk).isSuccess) live.start() else live.cancel()
            }
            ensureActive()
            if (recording.durationMillis < MIN_RECORDING_DURATION_MS || recording.wav.isEmpty()) {
                val error = if (recording.durationMillis == 0L || recording.wav.isEmpty()) {
                    Res.string.detail_no_audio
                } else {
                    Res.string.detail_recording_too_short
                }
                _sideEffects.emit(resourceError(error))
                return@coroutineScope
            }

            _state.update { it.copy(isRecording = false, isProcessingVoice = true) }
            val streamed = if (recording.canStream) {
                chunks.close()
                try {
                    withTimeoutOrNull(FINAL_TIMEOUT_MS) { live.await() }
                } catch (_: CancellationException) {
                    ensureActive()
                    null
                }
            } else {
                null
            }
            live.cancel()
            ensureActive()
            val result = when {
                streamed != null -> Result.success(streamed)
                networkMonitor.isCurrentlyOnline() -> voiceCoordinator.parse(isTaskList, listId, recording.wav)
                else -> {
                    _sideEffects.emit(resourceError(Res.string.detail_no_connection))
                    return@coroutineScope
                }
            }
            ensureActive()
            result.fold(
                onSuccess = { suggestions ->
                    if (suggestions.transcription.isBlank()) {
                        _sideEffects.emit(resourceError(Res.string.detail_speech_not_recognized))
                    } else {
                        _state.update {
                            it.copy(
                                isProcessingVoice = false,
                                voiceTranscription = suggestions.transcription,
                                parsedVoiceItems = suggestions.items,
                                parsedVoiceTasks = suggestions.tasks,
                                showVoiceSheet = true,
                            )
                        }
                    }
                },
                onFailure = { error ->
                    _sideEffects.emit(repositoryError(error.message, Res.string.detail_voice_process_failed))
                },
            )
        } finally {
            live.cancel()
            chunks.cancel()
        }
    }

    private fun cancelRecording() {
        if (recordingStop == null) return
        voiceJob?.cancel()
        resetRecording()
    }

    private fun resetRecording() {
        recordingStop = null
        voiceJob = null
        _state.update {
            if (it.showVoiceSheet) it else it.copy(
                isRecording = false,
                isProcessingVoice = false,
                voiceTranscription = "",
            )
        }
    }

    override fun close() {
        cancelRecording()
        super.close()
    }

    private fun confirmVoiceItems() {
        if (isTaskList) {
            confirmVoiceTasks()
            return
        }

        val selected = _state.value.parsedVoiceItems.filter { it.isSelected }
        if (selected.isEmpty()) {
            _state.update { it.copy(showVoiceSheet = false, parsedVoiceItems = emptyList(), voiceTranscription = "") }
            return
        }

        scope.launch {
            voiceCoordinator.confirmItems(listId, selected).fold(
                onSuccess = {
                    _state.update { it.copy(showVoiceSheet = false, parsedVoiceItems = emptyList(), voiceTranscription = "") }
                    loadItems()
                },
                onFailure = { error ->
                    _sideEffects.emit(repositoryError(error.message, Res.string.detail_add_items_failed))
                },
            )
        }
    }

    private fun confirmVoiceTasks() {
        val selected = _state.value.parsedVoiceTasks.filter { it.isSelected }
        if (selected.isEmpty()) {
            _state.update { it.copy(showVoiceSheet = false, parsedVoiceTasks = emptyList(), voiceTranscription = "") }
            return
        }

        scope.launch {
            voiceCoordinator.confirmTasks(listId, selected).fold(
                onSuccess = {
                    _state.update { it.copy(showVoiceSheet = false, parsedVoiceTasks = emptyList(), voiceTranscription = "") }
                    loadItems()
                },
                onFailure = { error ->
                    _sideEffects.emit(repositoryError(error.message, Res.string.detail_add_tasks_failed))
                },
            )
        }
    }

    private fun completionMessage(completed: Boolean): UiText {
        val resource = when {
            isTaskList && completed -> Res.string.detail_task_completed
            isTaskList -> Res.string.detail_task_pending
            completed -> Res.string.detail_item_completed
            else -> Res.string.detail_item_pending
        }
        return UiText.StringResourceText(resource)
    }

    private fun deleteMessage(): UiText =
        UiText.StringResourceText(if (isTaskList) Res.string.detail_task_deleted else Res.string.detail_item_deleted)

    private fun updateFailureResource(): StringResource =
        if (isTaskList) Res.string.detail_task_update_failed else Res.string.detail_update_failed

    private fun deleteFailureResource(): StringResource =
        if (isTaskList) Res.string.detail_task_delete_failed else Res.string.detail_delete_failed

    private fun resourceError(resource: StringResource) =
        ListDetailSideEffect.ShowError(UiText.StringResourceText(resource))

    private fun repositoryError(message: String?, fallback: StringResource) =
        ListDetailSideEffect.ShowError(UiText.fromError(message, fallback))

    private fun observeRealtimeEvents() {
        scope.launch {
            realtimeService.events.collect { event ->
                when (event) {
                    is HouseholdEvent.ItemCreated,
                    is HouseholdEvent.ItemUpdated,
                    is HouseholdEvent.ItemCompleted,
                    is HouseholdEvent.ItemUncompleted,
                    is HouseholdEvent.ItemDeleted,
                    is HouseholdEvent.TaskCreated,
                    is HouseholdEvent.TaskUpdated,
                    is HouseholdEvent.TaskCompleted,
                    is HouseholdEvent.TaskUncompleted,
                    is HouseholdEvent.TaskDeleted -> loadItems()
                    else -> {}
                }
            }
        }
    }

    private fun observePendingSyncCount() {
        scope.launch {
            offlineQueue.actions
                .map { it.size }
                .distinctUntilChanged()
                .collect { count ->
                    _state.update { it.copy(pendingSyncCount = count) }
                }
        }
    }

    private fun observeReconnection() {
        scope.launch {
            signalRClient.connectionState
                .collect { connectionState ->
                    if (connectionState == ConnectionState.Connected) {
                        loadItems()
                    }
                }
        }
    }

    private sealed class EntryOperation(open val id: Long) {
        data class Completion(
            override val id: Long,
            val entry: ListEntryUi,
            val fromCompleted: Boolean,
            val toCompleted: Boolean,
        ) : EntryOperation(id)

        data class PendingDelete(
            override val id: Long,
            val entry: ListEntryUi,
            val wasCompleted: Boolean,
        ) : EntryOperation(id)
    }

    companion object {
        private const val MIN_RECORDING_DURATION_MS = 1500L
        private const val FINAL_TIMEOUT_MS = 8_000L
        private const val COMPLETION_EXIT_DELAY_MS = 450L
    }
}
