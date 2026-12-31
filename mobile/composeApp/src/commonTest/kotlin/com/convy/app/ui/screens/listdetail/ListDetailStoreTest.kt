package com.convy.app.ui.screens.listdetail

import com.convy.app.generated.resources.*
import com.convy.app.util.UiText
import com.convy.shared.config.ApiConfig
import com.convy.shared.data.offline.OfflineActionQueue
import com.convy.shared.data.remote.HouseholdRealtimeService
import com.convy.shared.data.remote.SignalRClient
import com.convy.shared.data.remote.TokenProvider
import com.convy.shared.domain.model.DuplicateCheck
import com.convy.shared.domain.model.ListItem
import com.convy.shared.domain.model.ParsedItem
import com.convy.shared.domain.model.ParsedTask
import com.convy.shared.domain.model.TaskItem
import com.convy.shared.domain.model.TaskPriority
import com.convy.shared.domain.model.TaskVoiceParseResult
import com.convy.shared.domain.model.User
import com.convy.shared.domain.model.VoiceParseResult
import com.convy.shared.domain.model.VoiceSuggestions
import com.convy.shared.domain.repository.AuthRepository
import com.convy.shared.domain.repository.ItemRepository
import com.convy.shared.domain.repository.LiveVoiceRepository
import com.convy.shared.domain.repository.TaskRepository
import com.convy.shared.platform.AudioRecorder
import com.convy.shared.platform.FileStorage
import com.convy.shared.platform.NetworkMonitor
import com.convy.shared.platform.VoiceRecording
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import kotlinx.serialization.json.Json
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertTrue

@OptIn(ExperimentalCoroutinesApi::class)
class ListDetailStoreTest {
    @Test
    fun `delete request emits confirmation and keeps item visible`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val itemRepository = FakeItemRepository(items = mutableListOf(listItem(id = "item-1")))
            val store = createStore(itemRepository = itemRepository)
            val sideEffects = mutableListOf<ListDetailSideEffect>()
            backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) {
                store.sideEffects.toList(sideEffects)
            }
            runCurrent()

            store.processIntent(ListDetailIntent.RequestDeleteItem("item-1"))
            runCurrent()

            assertEquals(listOf("item-1"), store.state.value.pendingEntries.map { it.id })
            assertEquals(emptyList(), itemRepository.deletedItemIds)
            val confirmation = sideEffects.filterIsInstance<ListDetailSideEffect.ShowDeleteConfirmation>().single()
            assertEquals("item-1", confirmation.itemId)
            val message = confirmation.message as UiText.StringResourceText
            assertEquals(Res.string.detail_delete_confirm, message.res)
            assertEquals(listOf("Milk"), message.args)
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `confirmed delete creates pending delete undo and removes item locally`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val itemRepository = FakeItemRepository(items = mutableListOf(listItem(id = "item-1")))
            val store = createStore(itemRepository = itemRepository)
            val sideEffects = mutableListOf<ListDetailSideEffect>()
            backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) {
                store.sideEffects.toList(sideEffects)
            }
            runCurrent()

            store.processIntent(ListDetailIntent.DeleteItem("item-1"))
            runCurrent()

            assertEquals(emptyList(), store.state.value.pendingEntries.map { it.id })
            assertEquals(emptyList(), itemRepository.deletedItemIds)
            val undo = sideEffects.filterIsInstance<ListDetailSideEffect.ShowUndo>().single()
            assertTrue(undo.isPendingDelete)
            val message = undo.message as UiText.StringResourceText
            assertEquals(Res.string.detail_item_deleted, message.res)
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `undo after confirmed delete restores item before remote commit`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val itemRepository = FakeItemRepository(items = mutableListOf(listItem(id = "item-1")))
            val store = createStore(itemRepository = itemRepository)
            val sideEffects = mutableListOf<ListDetailSideEffect>()
            backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) {
                store.sideEffects.toList(sideEffects)
            }
            runCurrent()

            store.processIntent(ListDetailIntent.DeleteItem("item-1"))
            runCurrent()
            val operationId = sideEffects.filterIsInstance<ListDetailSideEffect.ShowUndo>().single().operationId

            store.processIntent(ListDetailIntent.UndoOperation(operationId))
            runCurrent()

            assertEquals(listOf("item-1"), store.state.value.pendingEntries.map { it.id })
            assertEquals(emptyList(), itemRepository.deletedItemIds)
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `pending item delete is committed before navigating away`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val itemRepository = FakeItemRepository(items = mutableListOf(listItem(id = "item-1")))
            val store = createStore(itemRepository = itemRepository)
            val sideEffects = mutableListOf<ListDetailSideEffect>()
            backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) {
                store.sideEffects.toList(sideEffects)
            }
            runCurrent()

            store.processIntent(ListDetailIntent.DeleteItem("item-1"))
            runCurrent()
            store.processIntent(ListDetailIntent.NavigateBack)
            runCurrent()

            assertEquals(listOf("item-1"), itemRepository.deletedItemIds)
            assertTrue(sideEffects.any { it is ListDetailSideEffect.NavigateBack })
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `pending task delete is committed before navigating away`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val taskRepository = FakeTaskRepository(tasks = mutableListOf(taskItem(id = "task-1")))
            val store = createStore(taskRepository = taskRepository, listType = "Tasks")
            val sideEffects = mutableListOf<ListDetailSideEffect>()
            backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) {
                store.sideEffects.toList(sideEffects)
            }
            runCurrent()

            store.processIntent(ListDetailIntent.DeleteItem("task-1"))
            runCurrent()
            store.processIntent(ListDetailIntent.NavigateBack)
            runCurrent()

            assertEquals(listOf("task-1"), taskRepository.deletedTaskIds)
            assertTrue(sideEffects.any { it is ListDetailSideEffect.NavigateBack })
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `refresh with existing entries keeps list content visible while request is in flight`() = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            val itemRepository = RefreshingItemRepository(
                initialItems = listOf(listItem(id = "item-1")),
            )
            val store = createStore(itemRepository = itemRepository)
            runCurrent()
            assertEquals(listOf("item-1"), store.state.value.pendingEntries.map { it.id })
            assertEquals(false, store.state.value.isLoading)

            val refreshResult = CompletableDeferred<Result<List<ListItem>>>()
            itemRepository.nextLoad = refreshResult
            store.processIntent(ListDetailIntent.Refresh)
            runCurrent()

            assertEquals(listOf("item-1"), store.state.value.pendingEntries.map { it.id })
            assertEquals(false, store.state.value.isLoading)

            refreshResult.complete(Result.success(listOf(listItem(id = "item-2"))))
            runCurrent()
            assertEquals(listOf("item-2"), store.state.value.pendingEntries.map { it.id })
            store.close()
        } finally {
            Dispatchers.resetMain()
        }
    }

    @Test
    fun `partials preview during capture and only a committed final opens the review sheet`() = voiceTest {
        val voice = FakeLiveVoice()
        val recorder = FakeAudioRecorder()
        val store = createStore(liveVoice = voice, audioRecorder = recorder)
        store.processIntent(ListDetailIntent.StartRecording)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        assertEquals(1, recorder.starts)
        assertTrue(store.state.value.isRecording)
        assertEquals("Milk", store.state.value.voiceTranscription)
        assertEquals(false, store.state.value.showVoiceSheet)
        assertEquals(0, voice.commits)

        store.processIntent(ListDetailIntent.StopRecording)
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertTrue(store.state.value.isProcessingVoice)
        assertEquals(1, voice.commits)
        voice.final.complete(Result.success(VoiceParseResult("Milk and tea", listOf(ParsedItem("Tea", 1, null)))))
        runCurrent()
        assertEquals("Milk and tea", store.state.value.voiceTranscription)
        assertEquals("Tea", store.state.value.parsedVoiceItems.single().title)
        assertTrue(store.state.value.showVoiceSheet)
        assertTrue(recorder.released)
        store.close()
    }

    @Test
    fun `a failed live result falls back once with the complete recording`() = voiceTest {
        val voice = FakeLiveVoice()
        val items = FakeItemRepository()
        val recorder = FakeAudioRecorder()
        val store = createStore(itemRepository = items, liveVoice = voice, audioRecorder = recorder)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        voice.final.complete(Result.failure(IllegalStateException("Socket closed")))
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertContentEquals(recorder.wav, items.uploads.single())
        assertEquals("Fallback", store.state.value.voiceTranscription)
        store.close()
    }

    @Test
    fun `a stalled live response times out then uses the full upload`() = voiceTest {
        val items = FakeItemRepository()
        val store = createStore(itemRepository = items)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        advanceTimeBy(7_999)
        assertTrue(items.uploads.isEmpty())
        advanceTimeBy(1)
        runCurrent()
        assertEquals(1, items.uploads.size)
        assertTrue(store.state.value.showVoiceSheet)
        store.close()
    }

    @Test
    fun `unsupported sample rate uses upload without committing an empty stream`() = voiceTest {
        val voice = FakeLiveVoice()
        val items = FakeItemRepository()
        val store = createStore(
            itemRepository = items,
            liveVoice = voice,
            audioRecorder = FakeAudioRecorder(canStream = false),
        )
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertEquals(0, voice.commits)
        assertEquals(1, items.uploads.size)
        store.close()
    }

    @Test
    fun `a saturated buffer abandons stale live audio and uploads only the complete WAV`() = voiceTest {
        val voice = FakeLiveVoice()
        val items = FakeItemRepository()
        val recorder = FakeAudioRecorder(initialChunkCount = 40)
        val store = createStore(itemRepository = items, liveVoice = voice, audioRecorder = recorder)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertEquals(0, voice.commits)
        assertContentEquals(recorder.wav, items.uploads.single())
        store.close()
    }

    @Test
    fun `cancel during final processing cannot trigger upload or reopen the sheet`() = voiceTest {
        val items = FakeItemRepository()
        val voice = FakeLiveVoice()
        val store = createStore(itemRepository = items, liveVoice = voice)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertTrue(store.state.value.isProcessingVoice)
        store.processIntent(ListDetailIntent.CancelRecording)
        voice.final.complete(Result.success(VoiceParseResult("Milk", emptyList())))
        advanceUntilIdle()
        assertTrue(items.uploads.isEmpty())
        assertEquals(VoiceActionMode.Idle, store.state.value.voiceActionMode)
        assertEquals(false, store.state.value.showVoiceSheet)
        store.close()
    }

    @Test
    fun `a valid silent result is not transcribed a second time`() = voiceTest {
        val items = FakeItemRepository()
        val voice = FakeLiveVoice()
        val store = createStore(itemRepository = items, liveVoice = voice)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        voice.final.complete(Result.success(VoiceParseResult("", emptyList())))
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertTrue(items.uploads.isEmpty())
        assertEquals(VoiceActionMode.Idle, store.state.value.voiceActionMode)
        assertEquals(false, store.state.value.showVoiceSheet)
        store.close()
    }

    @Test
    fun `task dictation keeps voice metadata for review`() = voiceTest {
        val voice = FakeLiveVoice()
        val store = createStore(liveVoice = voice, listType = "Tasks")
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        voice.final.complete(
            Result.success(TaskVoiceParseResult("Call Sam", listOf(ParsedTask("Call Sam", priority = TaskPriority.High)))),
        )
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertTrue(voice.taskMode)
        assertEquals(TaskPriority.High, store.state.value.parsedVoiceTasks.single().priority)
        assertTrue(store.state.value.showVoiceSheet)
        store.close()
    }

    @Test
    fun `cancel and close release capture without committing or uploading`() = voiceTest {
        val voice = FakeLiveVoice()
        val recorder = FakeAudioRecorder()
        val items = FakeItemRepository()
        val store = createStore(itemRepository = items, liveVoice = voice, audioRecorder = recorder)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.CancelRecording)
        runCurrent()
        assertTrue(recorder.released)
        assertEquals("", store.state.value.voiceTranscription)
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.close()
        runCurrent()
        assertTrue(recorder.released)
        assertEquals(0, voice.commits)
        assertTrue(items.uploads.isEmpty())
        assertEquals(false, store.state.value.showVoiceSheet)
    }

    @Test
    fun `short capture discards all audio including partial results`() = voiceTest {
        val voice = FakeLiveVoice()
        val items = FakeItemRepository()
        val store = createStore(
            itemRepository = items,
            liveVoice = voice,
            audioRecorder = FakeAudioRecorder(durationMillis = 1499L),
        )
        store.processIntent(ListDetailIntent.StartRecording)
        runCurrent()
        store.processIntent(ListDetailIntent.StopRecording)
        runCurrent()
        assertEquals(0, voice.commits)
        assertTrue(items.uploads.isEmpty())
        assertEquals("", store.state.value.voiceTranscription)
        assertEquals(VoiceActionMode.Idle, store.state.value.voiceActionMode)
        store.close()
    }

    private fun voiceTest(block: suspend TestScope.() -> Unit) = runTest {
        Dispatchers.setMain(StandardTestDispatcher(testScheduler))
        try {
            block()
        } finally {
            Dispatchers.resetMain()
        }
    }

    private fun createStore(
        itemRepository: ItemRepository = FakeItemRepository(),
        taskRepository: TaskRepository = FakeTaskRepository(),
        listType: String = "Shopping",
        liveVoice: LiveVoiceRepository = FakeLiveVoice(),
        audioRecorder: AudioRecorder = FakeAudioRecorder(),
    ): ListDetailStore {
        val json = Json { ignoreUnknownKeys = true }
        val signalRClient = SignalRClient(
            tokenProvider = object : TokenProvider {
                override suspend fun getToken(): String? = null
            },
            json = json,
            apiConfig = ApiConfig(protocol = "http", host = "127.0.0.1", port = 1),
        )

        return ListDetailStore(
            householdId = "home-1",
            listId = "list-1",
            listName = "Groceries",
            listType = listType,
            entryActions = ListDetailEntryActions(itemRepository, taskRepository),
            voiceCoordinator = ListDetailVoiceCoordinator(itemRepository, taskRepository, liveVoice),
            realtimeService = HouseholdRealtimeService(signalRClient, json),
            audioRecorder = audioRecorder,
            networkMonitor = FakeNetworkMonitor(),
            offlineQueue = OfflineActionQueue(FakeFileStorage(), json),
            signalRClient = signalRClient,
            authRepository = FakeAuthRepository(),
        )
    }

    private fun listItem(id: String) = ListItem(
        id = id,
        title = "Milk",
        quantity = null,
        unit = null,
        note = null,
        listId = "list-1",
        createdBy = "user-1",
        createdByName = "Luis",
        createdAt = "2026-05-29T10:00:00Z",
        isCompleted = false,
        completedBy = null,
        completedByName = null,
        completedAt = null,
        returnedToPendingBy = null,
        returnedToPendingByName = null,
        returnedToPendingAt = null,
        recurrenceFrequency = null,
        recurrenceInterval = null,
        nextDueDate = null,
    )

    private fun taskItem(id: String) = TaskItem(
        id = id,
        title = "Clean kitchen",
        note = null,
        listId = "list-1",
        createdBy = "user-1",
        createdByName = "Luis",
        createdAt = "2026-05-29T10:00:00Z",
        isCompleted = false,
        completedBy = null,
        completedByName = null,
        completedAt = null,
    )

    private class FakeItemRepository(
        private val items: MutableList<ListItem> = mutableListOf(),
    ) : ItemRepository {
        val deletedItemIds = mutableListOf<String>()

        override suspend fun getByList(listId: String, status: String?, createdBy: String?): Result<List<ListItem>> =
            Result.success(items.toList())

        override suspend fun create(
            listId: String,
            title: String,
            quantity: Int?,
            unit: String?,
            note: String?,
            recurrenceFrequency: Int?,
            recurrenceInterval: Int?,
        ): Result<String> = error("Not needed in this test")

        override suspend fun update(
            listId: String,
            itemId: String,
            title: String,
            quantity: Int?,
            unit: String?,
            note: String?,
            recurrenceFrequency: Int?,
            recurrenceInterval: Int?,
        ): Result<Unit> = error("Not needed in this test")

        override suspend fun delete(listId: String, itemId: String): Result<Unit> {
            deletedItemIds.add(itemId)
            items.removeAll { it.id == itemId }
            return Result.success(Unit)
        }

        override suspend fun complete(listId: String, itemId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun uncomplete(listId: String, itemId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun checkDuplicate(listId: String, title: String): Result<DuplicateCheck> =
            error("Not needed in this test")

        override suspend fun getSuggestions(householdId: String, query: String?): Result<List<String>> =
            error("Not needed in this test")

        val uploads = mutableListOf<ByteArray>()

        override suspend fun parseVoiceAudio(listId: String, audioData: ByteArray): Result<VoiceParseResult> {
            uploads.add(audioData)
            return Result.success(VoiceParseResult("Fallback", emptyList()))
        }

        override suspend fun batchCreate(listId: String, items: List<ParsedItem>, source: String): Result<List<String>> =
            error("Not needed in this test")
    }

    private class RefreshingItemRepository(
        private val initialItems: List<ListItem>,
    ) : ItemRepository {
        var nextLoad: CompletableDeferred<Result<List<ListItem>>>? = null

        override suspend fun getByList(listId: String, status: String?, createdBy: String?): Result<List<ListItem>> {
            val deferred = nextLoad
            if (deferred != null) {
                nextLoad = null
                return deferred.await()
            }
            return Result.success(initialItems)
        }

        override suspend fun create(
            listId: String,
            title: String,
            quantity: Int?,
            unit: String?,
            note: String?,
            recurrenceFrequency: Int?,
            recurrenceInterval: Int?,
        ): Result<String> = error("Not needed in this test")

        override suspend fun update(
            listId: String,
            itemId: String,
            title: String,
            quantity: Int?,
            unit: String?,
            note: String?,
            recurrenceFrequency: Int?,
            recurrenceInterval: Int?,
        ): Result<Unit> = error("Not needed in this test")

        override suspend fun delete(listId: String, itemId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun complete(listId: String, itemId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun uncomplete(listId: String, itemId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun checkDuplicate(listId: String, title: String): Result<DuplicateCheck> =
            error("Not needed in this test")

        override suspend fun getSuggestions(householdId: String, query: String?): Result<List<String>> =
            error("Not needed in this test")

        override suspend fun parseVoiceAudio(listId: String, audioData: ByteArray): Result<VoiceParseResult> =
            error("Not needed in this test")

        override suspend fun batchCreate(listId: String, items: List<ParsedItem>, source: String): Result<List<String>> =
            error("Not needed in this test")
    }

    private class FakeTaskRepository(
        private val tasks: MutableList<TaskItem> = mutableListOf(),
    ) : TaskRepository {
        val deletedTaskIds = mutableListOf<String>()

        override suspend fun getByList(listId: String, status: String?, createdBy: String?): Result<List<TaskItem>> =
            Result.success(tasks.toList())

        override suspend fun create(
            listId: String,
            title: String,
            note: String?,
            assignedToUserId: String?,
            dueDate: String?,
            reminderAtUtc: String?,
            priority: TaskPriority,
        ): Result<String> =
            error("Not needed in this test")

        override suspend fun update(
            listId: String,
            taskId: String,
            title: String,
            note: String?,
            assignedToUserId: String?,
            dueDate: String?,
            reminderAtUtc: String?,
            priority: TaskPriority,
        ): Result<Unit> =
            error("Not needed in this test")

        override suspend fun delete(listId: String, taskId: String): Result<Unit> {
            deletedTaskIds.add(taskId)
            tasks.removeAll { it.id == taskId }
            return Result.success(Unit)
        }

        override suspend fun complete(listId: String, taskId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun uncomplete(listId: String, taskId: String): Result<Unit> =
            error("Not needed in this test")

        override suspend fun parseVoiceAudio(listId: String, audioData: ByteArray): Result<TaskVoiceParseResult> =
            error("Not needed in this test")

        override suspend fun batchCreate(listId: String, tasks: List<ParsedTask>): Result<Unit> =
            error("Not needed in this test")
    }

    private class FakeAudioRecorder(
        private val canStream: Boolean = true,
        private val durationMillis: Long = 1500L,
        private val initialChunkCount: Int = 1,
    ) : AudioRecorder {
        val wav = byteArrayOf(1, 2, 3, 4)
        var starts = 0
        var released = false

        override suspend fun record(stop: Deferred<Unit>, onPcm: (ByteArray) -> Unit): VoiceRecording {
            starts++
            released = false
            try {
                if (canStream) repeat(initialChunkCount) { onPcm(byteArrayOf(1, 2)) }
                stop.await()
                if (canStream) onPcm(byteArrayOf(3, 4))
                return VoiceRecording(wav, durationMillis, canStream)
            } finally {
                released = true
            }
        }
    }

    private class FakeLiveVoice : LiveVoiceRepository {
        val final = CompletableDeferred<Result<VoiceSuggestions>>()
        var commits = 0
        var taskMode = false

        override suspend fun parse(
            listId: String,
            isTaskList: Boolean,
            chunks: Flow<ByteArray>,
            onPartial: (String) -> Unit,
        ): Result<VoiceSuggestions> {
            taskMode = isTaskList
            chunks.collect { onPartial("Milk") }
            commits++
            return final.await()
        }
    }

    private class FakeNetworkMonitor : NetworkMonitor {
        override val isOnline = MutableStateFlow(true)
        override fun isCurrentlyOnline(): Boolean = true
    }

    private class FakeFileStorage : FileStorage {
        private val files = mutableMapOf<String, String>()
        override suspend fun read(filename: String): String? = files[filename]
        override suspend fun write(filename: String, content: String) {
            files[filename] = content
        }
    }

    private class FakeAuthRepository : AuthRepository {
        override suspend fun signIn(email: String, password: String): Result<User> =
            error("Not needed in this test")

        override suspend fun signUp(email: String, password: String, displayName: String): Result<User> =
            error("Not needed in this test")

        override suspend fun signInWithGoogle(): Result<User> =
            error("Not needed in this test")

        override suspend fun signOut() = Unit

        override suspend fun getCurrentUser(): User? = User(
            id = "user-1",
            displayName = "Luis",
            email = "luis@example.com",
            createdAt = "2026-05-29T09:00:00Z",
        )

        override suspend fun getIdToken(): String? = null
    }
}
