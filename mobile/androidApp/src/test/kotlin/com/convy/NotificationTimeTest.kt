package com.convy

import kotlin.test.Test
import kotlin.test.assertEquals

class NotificationTimeTest {
    @Test
    fun delayedDeliveryUsesTheOriginalEventTime() {
        assertEquals(1_750_000_000_123L, notificationTimeMillis(1_750_000_000_123L, 1_750_000_005_000L, 1_750_003_600_000L))
    }

    @Test
    fun olderMessagesUseFcmSendTime() {
        assertEquals(2000L, notificationTimeMillis(null, 2000L, 5000L))
        assertEquals(2000L, notificationTimeMillis(0L, 2000L, 5000L))
    }

    @Test
    fun missingOrInvalidValuesUseTimeOfReceipt() {
        assertEquals(5000L, notificationTimeMillis(null, 0L, 5000L))
        assertEquals(5000L, notificationTimeMillis(-1L, -1L, 5000L))
    }
}
