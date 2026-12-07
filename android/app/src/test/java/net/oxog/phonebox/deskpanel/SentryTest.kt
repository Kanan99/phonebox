package net.oxog.phonebox.deskpanel

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SentryTest {
    // ------------------------------------------------------------------------------------------------ motion

    private val w = 320
    private val h = 240

    /** A synthetic Y plane: [fill] gives each pixel's luma; rows padded to [rowStride] like a real camera buffer. */
    private fun frame(rowStride: Int = w + 64, pixelStride: Int = 1, fill: (x: Int, y: Int) -> Int): ByteArray {
        val b = ByteArray(rowStride * h)
        for (y in 0 until h) for (x in 0 until w) b[y * rowStride + x * pixelStride] = fill(x, y).coerceIn(0, 255).toByte()
        return b
    }

    /** A grey room with a little sensor noise that changes every frame. */
    private fun room(seed: Int, level: Int = 100) = frame { x, y -> level + ((x * 31 + y * 17 + seed * 7) % 5) - 2 }

    /** The room with a dark figure covering [share] of its width, full height. */
    private fun figure(seed: Int, share: Double) = frame { x, y ->
        if (x < w * share) 20 else 100 + ((x * 31 + y * 17 + seed * 7) % 5) - 2
    }

    private fun MotionDetector.feed(f: ByteArray, at: Long, rowStride: Int = w + 64, pixelStride: Int = 1) =
        analyze(f, w, h, rowStride, pixelStride, at)

    @Test
    fun aStillRoomIsNoMotion() {
        val d = MotionDetector()
        var t = 0L
        repeat(40) { i -> val r = d.feed(room(i), t); assertFalse(r.motion); assertTrue(r.fraction < 0.01); t += 250 }
    }

    @Test
    fun someoneWalkingInIsMotionAfterTheWarmUp() {
        val d = MotionDetector()
        var t = 0L
        repeat(20) { i -> d.feed(room(i), t); t += 250 } // 5 s: past the 3 s warm-up
        val first = d.feed(figure(1, 0.2), t); t += 250
        assertFalse("one frame is not enough (noise)", first.motion)
        assertEquals(0.2, first.fraction, 0.03)
        val second = d.feed(figure(2, 0.2), t)
        assertTrue(second.motion)
    }

    @Test
    fun nothingCountsDuringTheWarmUp() {
        val d = MotionDetector()
        d.feed(room(0), 0)
        for (t in listOf(250L, 500L, 750L, 1000L)) assertFalse(d.feed(figure(t.toInt(), 0.5), t).motion)
    }

    @Test
    fun aWholeFrameBrightnessShiftIsNotMotion() {
        val d = MotionDetector()
        var t = 0L
        repeat(20) { i -> d.feed(room(i), t); t += 250 }
        // auto exposure brightens everything by 40 levels at once
        repeat(4) { i -> assertFalse(d.feed(room(i, level = 140), t).motion); t += 250 }
    }

    @Test
    fun theCooldownHoldsTheNextMotionBack() {
        val d = MotionDetector()
        d.configure(SentrySettings(sensitivity = 50, cooldownSec = 30))
        var t = 0L
        repeat(20) { i -> d.feed(room(i), t); t += 250 }
        var events = 0
        // the figure moves back and forth for 20 s: always changed against the background
        repeat(80) { i -> if (d.feed(figure(i, if (i % 2 == 0) 0.25 else 0.6), t).motion) events++; t += 250 }
        assertEquals(1, events)
        t += 30_000
        repeat(4) { i -> if (d.feed(figure(i, if (i % 2 == 0) 0.1 else 0.9), t).motion) events++; t += 250 }
        assertEquals(2, events)
    }

    @Test
    fun sensitivitySetsHowMuchOfTheFrameMustChange() {
        assertEquals(0.25, MotionDetector.thresholdFor(1), 1e-9)
        assertEquals(0.004, MotionDetector.thresholdFor(100), 1e-9)
        assertTrue(MotionDetector.thresholdFor(50) in 0.02..0.05)
        var last = 1.0
        for (s in 1..100) { val v = MotionDetector.thresholdFor(s); assertTrue(v < last); last = v }
        assertEquals(MotionDetector.thresholdFor(1), MotionDetector.thresholdFor(-5), 0.0)
        assertEquals(MotionDetector.thresholdFor(100), MotionDetector.thresholdFor(500), 0.0)
        // a 2 % change: seen at a high sensitivity, ignored at a low one
        fun seen(sensitivity: Int): Boolean {
            val d = MotionDetector()
            d.configure(SentrySettings(sensitivity = sensitivity))
            var t = 0L
            repeat(20) { i -> d.feed(room(i), t); t += 250 }
            return (0 until 3).any { i -> d.feed(figure(i, 0.02), t + i * 250L).motion }
        }
        assertTrue(seen(90))
        assertFalse(seen(20))
    }

    @Test
    fun interleavedPlanesAreReadByTheirPixelStride() {
        val d = MotionDetector()
        val stride = w * 2
        var t = 0L
        repeat(20) { i -> d.feed(frame(stride, 2) { x, y -> 100 + ((x + y + i) % 3) }, t, stride, 2); t += 250 }
        val moved = frame(stride, 2) { x, _ -> if (x < w / 3) 10 else 100 }
        assertFalse(d.feed(moved, t, stride, 2).motion)
        assertTrue(d.feed(moved, t + 250, stride, 2).motion)
    }

    // ------------------------------------------------------------------------------------------------ tamper

    private fun TamperDetector.rest(from: Long, ms: Long): Long {
        var t = from
        while (t < from + ms) { assertFalse(feed(0f, 0f, 9.81f, t)); t += 60 }
        return t
    }

    @Test
    fun aShortKnockIsNotTamper() {
        val d = TamperDetector()
        var t = d.rest(0, 2_500)
        // 240 ms of shaking: under the 400 ms debounce
        repeat(4) { assertFalse(d.feed(3f, 0f, 9.81f, t)); t += 60 }
        t = d.rest(t, 1_000)
        repeat(4) { assertFalse(d.feed(0f, 3f, 9.81f, t)); t += 60 }
    }

    @Test
    fun beingPickedUpIsTamperOnceThenTheCooldown() {
        val d = TamperDetector()
        var t = d.rest(0, 2_500)
        var fired = 0
        var deviation = 0f
        repeat(10) { if (d.feed(0f, 6f, 7.5f, t)) { fired++; deviation = d.deviation }; t += 60 } // tilted and held: 600 ms
        assertEquals(1, fired)
        assertEquals(6.4f, deviation, 0.1f) // what the tamper event reports
        // carried around for a while longer: no second alarm inside the cooldown
        repeat(200) { i -> if (d.feed(if (i % 2 == 0) 5f else -5f, 6f, 7f, t)) fired++; t += 60 }
        assertEquals(1, fired)
        // put down in a new position, then moved again after the cooldown
        t = d.rest(t + 30_000, 2_500)
        repeat(10) { if (d.feed(4f, 4f, 7f, t)) fired++; t += 60 }
        assertEquals(2, fired)
    }

    @Test
    fun nothingCountsWhileTheRestPositionIsLearned() {
        val d = TamperDetector()
        var t = 0L
        repeat(30) { assertFalse(d.feed(0f, 6f, 7.5f, t)); t += 60 } // still being placed
    }

    @Test
    fun aNewRestPositionIsLearnedAfterAnAlarm() {
        val d = TamperDetector(cooldownMs = 0)
        var t = d.rest(0, 2_500)
        var fired = 0
        repeat(8) { if (d.feed(0f, 9.81f, 0f, t)) fired++; t += 60 } // turned on its side
        assertEquals(1, fired)
        // left lying there: learned as the new rest, not an alarm every 400 ms
        repeat(100) { if (d.feed(0f, 9.81f, 0f, t)) fired++; t += 60 }
        assertEquals(1, fired)
    }

    // ------------------------------------------------------------------------------------------------ throttles

    @Test
    fun lightGoesAtMostOnceAMinuteAndOnlyWhenItChanged() {
        val l = SensorThrottle.light()
        assertTrue(l.offer(100.0, 0))
        assertFalse("inside the minute", l.offer(400.0, 30_000))
        assertFalse("hardly changed", l.offer(104.0, 61_000))
        assertTrue(l.offer(400.0, 61_000))
        assertFalse(l.offer(10.0, 100_000))
        assertTrue(l.offer(10.0, 121_001))
        assertFalse("5 lx at least in the dark", l.offer(13.0, 200_000))
    }

    @Test
    fun batteryGoesOnChangeAtMostOnceAMinute() {
        val b = SensorThrottle.battery()
        assertTrue(b.offer(80.0, 0))
        assertFalse(b.offer(79.0, 10_000))
        assertFalse(b.offer(80.0, 70_000))
        assertTrue(b.offer(78.0, 70_000))
    }

    @Test
    fun aChangeInsideTheMinuteIsSentWhenTheMinuteIsOver() {
        val l = SensorThrottle.light()
        assertTrue(l.offer(300.0, 0))
        assertFalse(l.offer(0.0, 20_000)) // the lamp went off: held back, not dropped
        assertEquals(40_000L, l.dueIn(20_000))
        assertNull("not before the minute is over", l.flush(59_999))
        assertEquals(0.0, l.flush(60_000)!!, 0.0)
        assertNull(l.dueIn(60_000))
        assertNull("sent once", l.flush(200_000))
        // a change that went back to what was last sent leaves nothing to send
        assertFalse(l.offer(300.0, 70_000))
        assertFalse(l.offer(1.0, 80_000))
        assertNull(l.flush(130_000))
        // the latest of several waits
        assertFalse(l.offer(300.0, 90_000))
        assertFalse(l.offer(500.0, 100_000))
        assertEquals(500.0, l.flush(120_000)!!, 0.0)
        l.offer(10.0, 130_000)
        l.reset()
        assertNull(l.dueIn(130_000))
    }

    @Test
    fun proximityGoesAtMostOnceIn5SecondsAndItsLastStateAlways() {
        val p = SensorThrottle.proximity()
        assertTrue(p.offer(0.0, 0))
        assertFalse(p.offer(0.0, 10))
        assertTrue(p.offer(1.0, 6_000))
        // a flapping sensor: one reading at most in 5 seconds, whatever it does meanwhile
        var sent = 0
        var computerHas = 1.0
        var value = 1.0
        for (t in 6_100L until 30_000L step 100) {
            value = if ((t / 300) % 2 == 0L) 0.0 else 1.0
            if (p.offer(value, t)) { sent++; computerHas = value }
            p.flush(t)?.let { sent++; computerHas = it }
        }
        assertTrue("sent $sent", sent <= 5)
        // once it settles, the computer has the state it settled on
        p.flush(40_000)?.let { computerHas = it }
        assertEquals(value, computerHas, 0.0)
        p.reset()
        assertTrue(p.offer(0.0, 40_100))
    }

    // ------------------------------------------------------------------------------------------------ readings

    @Test
    fun onlyTheLatestReadingOfEachKindWaits() {
        val r = SentryLatest<String>()
        r.put("light", "l1"); r.put("battery", "b1"); r.put("light", "l2")
        assertEquals(2, r.size())
        assertEquals("battery" to "b1", r.poll())
        val light = r.poll()!!
        assertEquals("light" to "l2", light)
        assertNull(r.poll())
        // could not be sent: back in front, unless a newer one came meanwhile
        r.put("proximity", "p1")
        r.putBack(light.first, light.second)
        assertEquals("light" to "l2", r.poll())
        val p = r.poll()!!
        r.put("proximity", "p2")
        r.putBack(p.first, p.second)
        assertEquals("proximity" to "p2", r.poll())
        assertNull(r.poll())
    }

    // ------------------------------------------------------------------------------------------------ a disarm on the phone

    private class Prefs { var value: String? = null }

    private fun pendingIn(prefs: Prefs) = PendingDisarm({ prefs.value }, { prefs.value = it })

    @Test
    fun aDisarmWaitsUntilTheComputerTookIt() {
        val prefs = Prefs()
        val p = pendingIn(prefs)
        assertTrue("nothing waits: nothing to send", p.deliver { error("not sent") })
        p.note(SentryEvents.json("disarmed", 1_800_000_000_000, null, SentryService.DISARMED_ON_PHONE))
        assertTrue(p.waiting)
        // the computer is out of reach: it stays, also for a new start of the app (it lives in the preferences)
        assertFalse(p.deliver { null })
        assertTrue(pendingIn(prefs).waiting)
        // refused (Sentry off, say): it stays too, for when the computer takes it
        assertTrue(p.deliver { 403 })
        assertTrue(p.waiting)
        var sent: String? = null
        assertTrue(p.deliver { sent = it; 204 })
        assertFalse(p.waiting)
        assertEquals("disarmed", JSONObject(sent!!).getString("type"))
        assertEquals(1_800_000_000_000, JSONObject(sent!!).getLong("at"))
    }

    @Test
    fun aNewerDisarmIsNotForgottenWithAnOlderOne() {
        val prefs = Prefs()
        val p = pendingIn(prefs)
        p.note("old")
        // while "old" is on its way, the phone is disarmed again
        assertTrue(p.deliver { p.note("new"); 204 })
        assertTrue(p.waiting)
        assertTrue(p.deliver { assertEquals("new", it); 204 })
        assertFalse(p.waiting)
        p.note("x")
        p.forget()
        assertFalse(p.waiting)
    }

    // ------------------------------------------------------------------------------------------------ offline queue

    @Test
    fun theQueueKeepsTheNewestItems() {
        val q = SentryQueue<String>(3, 1_000) { it.length.toLong() }
        for (s in listOf("a", "b", "c", "d", "e")) assertTrue(q.add(s))
        assertEquals(3, q.size())
        assertEquals(2, q.dropped)
        assertEquals(listOf("c", "d", "e"), generateSequence { q.poll() }.toList())
        assertNull(q.poll())
        assertEquals(0L, q.bytes())
    }

    @Test
    fun theQueueKeepsWithinItsBytes() {
        val q = SentryQueue<ByteArray>(10, 1_000) { it.size.toLong() }
        q.add(ByteArray(400)); q.add(ByteArray(400)); q.add(ByteArray(400))
        assertEquals(2, q.size())
        assertEquals(800L, q.bytes())
        assertFalse("bigger than the whole queue", q.add(ByteArray(1_001)))
        assertEquals(2, q.size())
    }

    @Test
    fun anItemPutBackGoesFirstAndIsTheOneDroppedWhenFull() {
        val q = SentryQueue<String>(2, 1_000) { 1 }
        q.add("a"); q.add("b")
        val a = q.poll()!!
        q.add("c")
        q.putBack(a) // the send failed; meanwhile "c" came
        assertEquals(listOf("b", "c"), generateSequence { q.poll() }.toList())
        q.add("x")
        q.putBack("y")
        assertEquals(listOf("y", "x"), generateSequence { q.poll() }.toList())
    }

    // ------------------------------------------------------------------------------------------------ JPEG rule

    @Test
    fun theLongestSideIsAtMost1600AndTheShapeIsKept() {
        assertEquals(1600 to 1200, SentryJpeg.fit(4000, 3000))
        assertEquals(1200 to 1600, SentryJpeg.fit(3000, 4000))
        assertEquals(1600 to 900, SentryJpeg.fit(1920, 1080))
        assertEquals(1600 to 1200, SentryJpeg.fit(1600, 1200))
        assertEquals("never enlarged", 640 to 480, SentryJpeg.fit(640, 480))
        assertEquals(1600 to 1, SentryJpeg.fit(10_000, 2))
    }

    @Test
    fun decodingSubsamplesNoFurtherThanTheTargetAllows() {
        assertEquals(2, SentryJpeg.sampleSize(4000, 3000)) // 2000 x 1500, then scaled to 1600
        assertEquals(1, SentryJpeg.sampleSize(1920, 1080))
        assertEquals(1, SentryJpeg.sampleSize(3199, 2400))
        assertEquals(2, SentryJpeg.sampleSize(3200, 2400))
        assertEquals(4, SentryJpeg.sampleSize(8000, 6000))
        for (size in listOf(1600 to 1200, 4000 to 3000, 8000 to 6000, 12_000 to 9_000)) {
            val s = SentryJpeg.sampleSize(size.first, size.second)
            assertTrue(maxOf(size.first, size.second) / s >= minOf(1600, maxOf(size.first, size.second)))
        }
    }

    @Test
    fun onlyAJpegWithinTheLimitIsSent() {
        val jpeg = ByteArray(1000).also { it[0] = 0xFF.toByte(); it[1] = 0xD8.toByte() }
        assertTrue(SentryJpeg.acceptable(jpeg))
        assertFalse(SentryJpeg.acceptable(ByteArray(1000)))
        val big = ByteArray(SentryJpeg.MAX_BYTES + 1).also { it[0] = 0xFF.toByte(); it[1] = 0xD8.toByte() }
        assertFalse(SentryJpeg.acceptable(big))
        assertTrue(SentryJpeg.MAX_BYTES <= 1_500_000)
        assertEquals(80, SentryJpeg.QUALITIES.first())
    }

    // ------------------------------------------------------------------------------------------------ agent messages

    @Test
    fun settingsAreClampedToTheAgentsRanges() {
        val s = SentrySettings.from(JSONObject("""{"sensitivity":500,"cooldownSec":1,"snapshotOnMotion":false,"tamperAlert":"yes","camera":"side"}"""))
        assertEquals(100, s.sensitivity)
        assertEquals(5, s.cooldownSec)
        assertFalse(s.snapshotOnMotion)
        assertTrue("not a boolean: the default stays", s.tamperAlert)
        assertEquals("front", s.camera)
        assertEquals(SentrySettings(), SentrySettings.parse("{}"))
        assertNull(SentrySettings.parse("not json"))
        assertEquals(3600, SentrySettings.from(JSONObject("""{"cooldownSec":1e9}""")).cooldownSec)
    }

    @Test
    fun theStateCarriesASafeRequestId() {
        val st = SentryState.parse("""{"enabled":true,"armed":true,"sensitivity":70,"cooldownSec":60,"snapshotRequest":"a1b2"}""", SentrySettings(camera = "back"))!!
        assertTrue(st.enabled && st.armed)
        assertEquals(70, st.settings.sensitivity)
        assertEquals("back", st.settings.camera)
        assertEquals("a1b2", st.snapshotRequest)
        assertNull(SentryState.parse("""{"enabled":true,"armed":false,"snapshotRequest":null}""", SentrySettings())!!.snapshotRequest)
        assertEquals("42", SentryState.requestId(42))
        assertNull(SentryState.requestId("../x?y=1"))
        assertNull(SentryState.requestId("x".repeat(65)))
        assertNull(SentryState.parse("<html>", SentrySettings()))
    }

    @Test
    fun eventsFollowTheContract() {
        val j = JSONObject(SentryEvents.json("motion", 1_700_000_000_000, 0.123456, "x".repeat(300) + "\n"))
        assertEquals("motion", j.getString("type"))
        assertEquals(1_700_000_000_000, j.getLong("at"))
        assertEquals(0.123, j.getDouble("value"), 1e-9)
        assertEquals(200, j.getString("detail").length)
        val bare = JSONObject(SentryEvents.json("armed", 1, Double.NaN, null))
        assertFalse(bare.has("value"))
        assertFalse(bare.has("detail"))
        assertTrue(SentryEvents.json("error", 1, null, "y".repeat(5000)).length < 4096)
    }
}
