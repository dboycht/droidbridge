package io.github.dboycht.droidbridge

import org.junit.Assert.*
import org.junit.Test

class CameraSessionTest {
    private val session = CameraSession()
    private var photoStops = 0
    private var webcamStops = 0
    private val photo = Runnable { photoStops++ }
    private val webcam = Runnable { webcamStops++ }

    @Test fun offlineRequestsCannotClaimCamera() {
        assertFalse(session.acquire(photo))
        session.connect()
        assertTrue(session.acquire(webcam))
        session.disconnect()
        assertFalse(session.acquire(photo))
    }

    @Test fun competingRequestCannotReplaceOrReleaseCurrentOwner() {
        session.connect()
        assertTrue(session.acquire(photo))
        assertFalse(session.acquire(webcam))
        session.release(webcam)
        assertFalse(session.acquire(webcam))
        session.disconnect()
        assertEquals(1, photoStops)
        assertEquals(0, webcamStops)
    }

    @Test fun rapidSwitchDoesNotRequireNewHandshake() {
        session.connect()
        repeat(50) {
            assertTrue(session.acquire(webcam))
            assertFalse(session.acquire(photo))
            session.release(webcam)
            assertTrue(session.acquire(photo))
            session.release(photo)
        }
        session.disconnect()
        assertEquals(0, photoStops + webcamStops)
    }

    @Test fun staleActivityCleanupAfterReconnectCannotFreeNewOwner() {
        session.connect()
        assertTrue(session.acquire(photo))
        session.disconnect()
        session.disconnect()
        session.connect()
        assertTrue(session.acquire(webcam))
        session.release(photo)
        assertFalse(session.acquire(photo))
        session.disconnect()
        assertEquals(1, photoStops)
        assertEquals(1, webcamStops)
    }

    @Test fun disconnectClosesAdmissionBeforeCallback() {
        session.connect()
        assertTrue(session.acquire { assertFalse(session.acquire(webcam)) })
        session.disconnect()
    }
}
