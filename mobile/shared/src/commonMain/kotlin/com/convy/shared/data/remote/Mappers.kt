package com.convy.shared.data.remote

import com.convy.shared.data.remote.dto.*
import com.convy.shared.domain.model.*

fun UserDto.toDomain(): User = User(
    id = id,
    displayName = displayName,
    email = email,
    createdAt = createdAt,
)

fun NotificationPreferencesDto.toDomain(): NotificationPreferences = NotificationPreferences(
    itemsAdded = itemsAdded,
    tasksAdded = tasksAdded,
    itemsCompleted = itemsCompleted,
    tasksCompleted = tasksCompleted,
    taskReminders = taskReminders,
    itemTaskChanges = itemTaskChanges,
    listChanges = listChanges,
    memberChanges = memberChanges,
)

fun NotificationPreferences.toRequest(): UpdateNotificationPreferencesRequest =
    UpdateNotificationPreferencesRequest(
        itemsAdded = itemsAdded,
        tasksAdded = tasksAdded,
        itemsCompleted = itemsCompleted,
        tasksCompleted = tasksCompleted,
        taskReminders = taskReminders,
        itemTaskChanges = itemTaskChanges,
        listChanges = listChanges,
        memberChanges = memberChanges,
    )

fun HouseholdDto.toDomain(): Household = Household(
    id = id,
    name = name,
    createdBy = createdBy,
    createdAt = createdAt,
)

fun HouseholdDetailDto.toDomain(): HouseholdDetail = HouseholdDetail(
    id = id,
    name = name,
    createdBy = createdBy,
    createdAt = createdAt,
    members = members.map { it.toDomain() },
)

fun HouseholdMemberDto.toDomain(): HouseholdMember = HouseholdMember(
    userId = userId,
    displayName = displayName,
    email = email,
    role = when (role) {
        "Owner" -> HouseholdRole.Owner
        else -> HouseholdRole.Member
    },
    joinedAt = joinedAt,
)

fun HouseholdListDto.toDomain(): HouseholdList = HouseholdList(
    id = id,
    name = name,
    type = when (type) {
        "Shopping" -> ListType.Shopping
        else -> ListType.Tasks
    },
    householdId = householdId,
    createdBy = createdBy,
    createdAt = createdAt,
    isArchived = isArchived,
    archivedAt = archivedAt,
)

fun ListItemDto.toDomain(): ListItem = ListItem(
    id = id,
    title = title,
    quantity = quantity,
    unit = unit,
    note = note,
    listId = listId,
    createdBy = createdBy,
    createdByName = createdByName,
    createdAt = createdAt,
    isCompleted = isCompleted,
    completedBy = completedBy,
    completedByName = completedByName,
    completedAt = completedAt,
    returnedToPendingBy = returnedToPendingBy,
    returnedToPendingByName = returnedToPendingByName,
    returnedToPendingAt = returnedToPendingAt,
    recurrenceFrequency = recurrenceFrequency,
    recurrenceInterval = recurrenceInterval,
    nextDueDate = nextDueDate,
)

fun TaskItemDto.toDomain(): TaskItem = TaskItem(
    id = id,
    title = title,
    note = note,
    listId = listId,
    createdBy = createdBy,
    createdByName = createdByName,
    createdAt = createdAt,
    isCompleted = isCompleted,
    completedBy = completedBy,
    completedByName = completedByName,
    completedAt = completedAt,
    assignedToUserId = assignedToUserId,
    assignedToUserName = assignedToUserName,
    dueDate = dueDate,
    reminderAtUtc = reminderAtUtc,
    reminderSentAtUtc = reminderSentAtUtc,
    priority = priority.toTaskPriority(),
)

fun ParsedTaskDto.toDomain(): ParsedTask = ParsedTask(
    title = title,
    note = note,
    assignedToUserId = assignedToUserId,
    assignedToUserName = assignedToUserName,
    dueDate = dueDate,
    reminderAtUtc = reminderAtUtc,
    priority = priority.toTaskPriority(),
    matchedExistingTask = matchedExistingTask,
)

private fun String.toTaskPriority(): TaskPriority =
    TaskPriority.entries.firstOrNull { it.name.equals(this, ignoreCase = true) } ?: TaskPriority.Normal

fun InviteDto.toDomain(): Invite = Invite(
    id = id,
    householdId = householdId,
    code = code,
    expiresAt = expiresAt,
    isValid = isValid,
    createdAt = createdAt,
)

fun DuplicateCheckResponseDto.toDomain(): DuplicateCheck = DuplicateCheck(
    hasPotentialDuplicates = hasPotentialDuplicates,
    potentialDuplicates = potentialDuplicates.map { it.toDomain() },
)

fun DuplicateItemDto.toDomain(): DuplicateItem = DuplicateItem(
    id = id,
    title = title,
    quantity = quantity,
    unit = unit,
)

fun ActivityLogEntryDto.toDomain(): ActivityLogEntry = ActivityLogEntry(
    id = id,
    householdId = householdId,
    entityType = entityType,
    entityId = entityId,
    actionType = actionType,
    performedBy = performedBy,
    performedByName = performedByName,
    createdAt = createdAt,
    metadata = metadata,
)

fun VoiceParseResponseDto.toDomain(): VoiceParseResult = VoiceParseResult(
    transcription = transcription,
    items = items.map { ParsedItem(it.title, it.quantity, it.unit, it.matchedExistingItem) },
)

fun TaskVoiceParseResponseDto.toDomain(): TaskVoiceParseResult = TaskVoiceParseResult(
    transcription = transcription,
    tasks = tasks.map { it.toDomain() },
)
