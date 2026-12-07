package net.oxog.phonebox.deskpanel

import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.pow
import kotlin.math.sqrt

// Sentry's decisions, kept apart from the camera and sensor plumbing in SentryService so the unit tests can feed them
// synthetic frames and readings on the JVM. Nothing here touches Android.

/** The agent's Sentry settings as the phone uses them, clamped to the ranges the agent's config allows. */
data class SentrySettings(
    val sensitivity: Int = 50,
    val cooldownSec: Int = 30,
    val snapshotOnMotion: Boolean = true,
    val tamperAlert: Boolean = true,
    /** "front" or "back". A desk panel stands with its screen to the room, so the front camera is the one that sees it. */
    val camera: String = "front",
) {
    fun json(): JSONObject = JSONObject().put("sensitivity", sensitivity).put("cooldownSec", cooldownSec)
        .put("snapshotOnMotion", snapshotOnMotion).put("tamperAlert", tamperAlert).put("camera", camera)

    companion object {
        /** Reads what the agent (state endpoint) or the panel (bridge) sent; anything missing or malformed keeps [base]. */
        fun from(j: JSONObject?, base: SentrySettings = SentrySettings()): SentrySettings {
            if (j == null) return base
            fun int(name: String, d: Int, lo: Int, hi: Int): Int {
                val v = j.opt(name)
                val n = (v as? Number)?.toDouble() ?: return d
                return if (n.isFinite()) n.toInt().coerceIn(lo, hi) else d
            }
            fun bool(name: String, d: Boolean): Boolean = j.opt(name) as? Boolean ?: d
            val cam = when (j.optString("camera", "")) { "front" -> "front"; "back" -> "back"; else -> base.camera }
            return SentrySettings(
                sensitivity = int("sensitivity", base.sensitivity, 1, 100),
                cooldownSec = int("cooldownSec", base.cooldownSec, 5, 3600),
                snapshotOnMotion = bool("snapshotOnMotion", base.snapshotOnMotion),
                tamperAlert = bool("tamperAlert", base.tamperAlert),
                camera = cam,
            )
        }

        fun parse(text: String?): SentrySettings? = try {
            if (text.isNullOrBlank() || text.length > 4096) null else from(JSONObject(text))
        } catch (_: Exception) { null }
    }
}

/** GET /api/sentry/state, as far as the phone acts on it. */
class SentryState(val enabled: Boolean, val armed: Boolean, val settings: SentrySettings, val snapshotRequest: String?) {
    companion object {
        fun parse(text: String, base: SentrySettings): SentryState? = try {
            val j = JSONObject(text)
            SentryState(
                enabled = j.optBoolean("enabled", false),
                armed = j.optBoolean("armed", false),
                settings = SentrySettings.from(j, base),
                snapshotRequest = requestId(j.opt("snapshotRequest")),
            )
        } catch (_: Exception) { null }

        private val REQUEST_ID = Regex("[A-Za-z0-9_.:-]{1,64}")

        /** A snapshot request id goes back into a query string: only a short, plain token is taken. */
        fun requestId(v: Any?): String? {
            val s = when (v) {
                null, JSONObject.NULL -> return null
                is Number -> if (v.toDouble() == Math.floor(v.toDouble())) v.toLong().toString() else v.toString()
                else -> v.toString()
            }
            return s.takeIf { REQUEST_ID.matches(it) }
        }
    }
}

/** POST /api/sentry/event bodies: type, phone clock, optional finite value, detail cut to the agent's 200 characters. */
object SentryEvents {
    val TYPES = setOf("armed", "disarmed", "motion", "tamper", "light", "proximity", "battery", "error")
    const val MAX_DETAIL = 200

    fun json(type: String, at: Long, value: Double? = null, detail: String? = null): String {
        require(type in TYPES) { "unknown Sentry event $type" }
        val j = JSONObject().put("type", type).put("at", at)
        if (value != null && value.isFinite()) j.put("value", Math.round(value * 1000) / 1000.0)
        if (!detail.isNullOrEmpty()) j.put("detail", detail.filter { it >= ' ' }.take(MAX_DETAIL))
        return j.toString()
    }
}

/**
 * Motion from a stream of small luma frames. Each frame is reduced to a grid of block means, compared with a running
 * background, and the share of blocks that moved away from it is the "changed fraction" the agent records. A whole-frame
 * brightness shift (auto exposure, a cloud) is taken out first, so it does not count as movement; a light switched on in
 * a dark room still shows up through the light sensor's event. Motion needs [confirmFrames] frames in a row over the
 * threshold (single noisy frames are common in low light) and none counts during the warm-up after a (re)start, while the
 * camera's exposure settles and the background is learned.
 */
class MotionDetector(
    private val gridW: Int = 64,
    private val gridH: Int = 48,
    /** How far (0..255) a block must differ from the background to count as changed. */
    private val pixelDelta: Float = 18f,
    private val warmUpMs: Long = 3_000,
    private val confirmFrames: Int = 2,
    /** Background adaptation per frame: slow, so a person walking through stays foreground for several frames. */
    private val alpha: Float = 0.05f,
) {
    class Result(val fraction: Double, val motion: Boolean)

    private val cells = gridW * gridH
    private var background: FloatArray? = null
    private val current = FloatArray(cells)
    private var startedAt = 0L
    private var over = 0
    private var lastMotionAt = Long.MIN_VALUE / 2

    var threshold: Double = thresholdFor(50)
        private set
    var cooldownMs: Long = 30_000

    fun configure(settings: SentrySettings) {
        threshold = thresholdFor(settings.sensitivity)
        cooldownMs = settings.cooldownSec * 1000L
    }

    /** Forget the background and warm up again (a new arm, or the camera was rebound). The cooldown is kept. */
    fun reset() {
        background = null
        over = 0
    }

    /**
     * [luma]: the Y plane as delivered (rows [rowStride] bytes apart, pixels [pixelStride] apart), [width] x [height].
     */
    fun analyze(luma: ByteArray, width: Int, height: Int, rowStride: Int, pixelStride: Int, nowMs: Long): Result {
        if (width < gridW || height < gridH) return Result(0.0, false)
        downscale(luma, width, height, rowStride, pixelStride)
        val bg = background
        if (bg == null) {
            background = current.copyOf()
            startedAt = nowMs
            over = 0
            return Result(0.0, false)
        }
        val shift = medianShift(bg)
        var changed = 0
        for (i in 0 until cells) if (abs(current[i] - shift - bg[i]) > pixelDelta) changed++
        val fraction = changed.toDouble() / cells
        val warming = nowMs - startedAt < warmUpMs
        // learn fast while warming up, then slowly; a moved chair becomes background within a minute or so
        val a = if (warming) 0.5f else alpha
        for (i in 0 until cells) bg[i] += a * (current[i] - bg[i])
        if (warming) return Result(fraction, false)
        over = if (fraction >= threshold) over + 1 else 0
        if (over < confirmFrames || nowMs - lastMotionAt < cooldownMs) return Result(fraction, false)
        lastMotionAt = nowMs
        over = 0
        return Result(fraction, true)
    }

    private val histogram = IntArray(511)

    /**
     * How much the whole picture got brighter or darker: the median block difference, not the mean, so a dark figure
     * covering a fifth of the frame does not drag the rest of the room over the threshold with it.
     */
    private fun medianShift(bg: FloatArray): Float {
        histogram.fill(0)
        for (i in 0 until cells) histogram[(current[i] - bg[i]).toInt().coerceIn(-255, 255) + 255]++
        var seen = 0
        for (bin in histogram.indices) {
            seen += histogram[bin]
            if (seen * 2 >= cells) return (bin - 255).toFloat()
        }
        return 0f
    }

    /** Block means on a [gridW] x [gridH] grid, from a 4 x 4 sample of each block (enough, and cheap at 4 frames a second). */
    private fun downscale(luma: ByteArray, width: Int, height: Int, rowStride: Int, pixelStride: Int) {
        val bw = width / gridW
        val bh = height / gridH
        val sx = max(1, bw / 4)
        val sy = max(1, bh / 4)
        for (gy in 0 until gridH) for (gx in 0 until gridW) {
            var sum = 0
            var n = 0
            var y = gy * bh
            while (y < (gy + 1) * bh) {
                var x = gx * bw
                val row = y * rowStride
                while (x < (gx + 1) * bw) {
                    val idx = row + x * pixelStride
                    if (idx < luma.size) { sum += luma[idx].toInt() and 0xFF; n++ }
                    x += sx
                }
                y += sy
            }
            current[gy * gridW + gx] = if (n == 0) 0f else sum.toFloat() / n
        }
    }

    companion object {
        /**
         * Sensitivity 1..100 to the changed fraction that counts as motion: 25 % of the frame at 1, 0.4 % at 100,
         * spaced evenly on a log scale (50 is about 3 %: a person crossing a room at a few metres).
         */
        fun thresholdFor(sensitivity: Int): Double {
            val s = sensitivity.coerceIn(1, 100)
            return 0.25 * (0.004 / 0.25).pow((s - 1) / 99.0)
        }
    }
}

/**
 * The phone being moved while armed (picked up, turned, knocked over). The resting gravity vector is learned for
 * [settleMs] after arming; a reading that stays more than [threshold] m/s² away from it for [debounceMs] is tamper
 * (a door slam or a footstep shakes the desk for less). After it fires the rest position is learned again, so a phone
 * that was only nudged into a new position does not alarm forever, and [cooldownMs] keeps one handling from sending a
 * burst.
 */
class TamperDetector(
    private val threshold: Float = 1.5f,
    private val debounceMs: Long = 400,
    private val settleMs: Long = 2_000,
    private val cooldownMs: Long = 30_000,
) {
    private var ref: FloatArray? = null
    private val sum = FloatArray(3)
    private var count = 0
    private var settleFrom = -1L
    private var aboveSince = -1L
    private var lastFired = Long.MIN_VALUE / 2

    /** The deviation of the last reading from the rest position, m/s² (0 while settling). */
    var deviation = 0f
        private set

    fun reset() {
        ref = null
        count = 0
        settleFrom = -1L
        aboveSince = -1L
        deviation = 0f
    }

    /** One accelerometer reading; true when it completes a tamper. */
    fun feed(x: Float, y: Float, z: Float, nowMs: Long): Boolean {
        val r = ref
        if (r == null) {
            settle(x, y, z, nowMs)
            return false
        }
        deviation = dist(x - r[0], y - r[1], z - r[2])
        if (deviation <= threshold) { aboveSince = -1L; return false }
        if (aboveSince < 0) aboveSince = nowMs
        if (nowMs - aboveSince < debounceMs) return false
        aboveSince = -1L
        if (nowMs - lastFired < cooldownMs) return false
        lastFired = nowMs
        val d = deviation
        reset()
        deviation = d // what fired stays readable for the event
        return true
    }

    private fun settle(x: Float, y: Float, z: Float, nowMs: Long) {
        deviation = 0f
        // still being handled (the readings wander from their own average): start learning again from here
        if (count > 0 && dist(x - sum[0] / count, y - sum[1] / count, z - sum[2] / count) > threshold) count = 0
        if (count == 0) { settleFrom = nowMs; sum.fill(0f) }
        sum[0] += x; sum[1] += y; sum[2] += z
        count++
        if (nowMs - settleFrom >= settleMs) ref = floatArrayOf(sum[0] / count, sum[1] / count, sum[2] / count)
    }

    private fun dist(a: Float, b: Float, c: Float) = sqrt(a * a + b * b + c * c)
}

/**
 * At most one event per [intervalMs], and only when the value moved enough from the one last sent ([changed]); the
 * first value always goes. A change that comes inside the interval is not lost: the latest one waits ([pending]) and
 * goes when the interval is over ([flush]), so the computer ends up with the value the sensor settled on (a lamp
 * switched on a few seconds after the last reading would otherwise show as dark until the next change).
 * Light and battery go at most once a minute, proximity at most once in 5 seconds (a flapping sensor coalesced).
 */
class SensorThrottle(private val intervalMs: Long, private val changed: (old: Double, new: Double) -> Boolean) {
    private var lastAt = Long.MIN_VALUE / 2
    private var last: Double? = null

    /** The latest value held back by the interval, or null. */
    var pending: Double? = null
        private set

    fun offer(value: Double, nowMs: Long): Boolean {
        val old = last
        if (old != null && !changed(old, value)) { pending = null; return false } // back where it was: nothing to send
        if (old != null && nowMs - lastAt < intervalMs) { pending = value; return false }
        send(value, nowMs)
        return true
    }

    /** The held-back value once its interval is over (it counts as sent then), else null. */
    fun flush(nowMs: Long): Double? {
        val value = pending ?: return null
        if (nowMs - lastAt < intervalMs) return null
        send(value, nowMs)
        return value
    }

    /** How long until [flush] has something to send (0: now), or null when nothing waits. */
    fun dueIn(nowMs: Long): Long? = if (pending == null) null else max(0L, lastAt + intervalMs - nowMs)

    private fun send(value: Double, nowMs: Long) {
        last = value
        lastAt = nowMs
        pending = null
    }

    fun reset() { last = null; lastAt = Long.MIN_VALUE / 2; pending = null }

    companion object {
        /** Lux: a tenth or 5 lx, whichever is more (a lamp, a door opening; not the drift of daylight). */
        fun light() = SensorThrottle(60_000) { a, b -> abs(b - a) >= max(5.0, a * 0.10) }
        /** Battery percent: any change, at most once a minute. */
        fun battery() = SensorThrottle(60_000) { a, b -> a != b }
        /**
         * Proximity 0/1: a change at most once in 5 seconds, the last one always. A hand waved over the phone, or a
         * sensor that flaps, would otherwise send a reading for each swing and crowd out the alerts.
         */
        fun proximity() = SensorThrottle(5_000) { a, b -> a != b }
    }
}

/**
 * The latest reading of each kind (light, proximity, battery) waiting for the computer. Only the newest matters, so a
 * new one replaces the one before instead of taking a place in the queue of alerts, which a sensor would otherwise
 * fill while the computer is out of reach. Thread-safe, like [SentryQueue].
 */
class SentryLatest<T> {
    private val items = LinkedHashMap<String, T>()

    @Synchronized
    fun put(key: String, item: T) {
        items.remove(key) // the newest goes last
        items[key] = item
    }

    @Synchronized
    fun poll(): Pair<String, T>? {
        val key = items.keys.firstOrNull() ?: return null
        return key to items.remove(key)!!
    }

    /** An item that could not be sent goes back, unless a newer one of its kind came meanwhile. */
    @Synchronized
    fun putBack(key: String, item: T) {
        if (key !in items) {
            val rest = LinkedHashMap(items)
            items.clear()
            items[key] = item
            items.putAll(rest)
        }
    }

    @Synchronized
    fun size(): Int = items.size
}

/**
 * A disarm made on the phone that the computer has not taken yet: the event's JSON, kept through [load] and [save]
 * (the app's preferences) so it outlives the service and the process. While it waits the phone must not arm on the
 * computer's word: the computer still says "armed" from before, and following it would turn the camera back on that the
 * owner just turned off. So whoever is about to arm sends it first ([deliver]); the computer then takes the disarm, or
 * keeps an arm it was given after it (docs/SENTRY.md), and only then is its state followed again.
 */
class PendingDisarm(private val load: () -> String?, private val save: (String?) -> Unit) {
    @Synchronized
    fun note(body: String) = save(body)

    val waiting: Boolean get() = load() != null

    @Synchronized
    fun forget() = save(null)

    /**
     * Sends the waiting disarm with [post], which returns the HTTP status, or null when the computer could not be
     * reached. It is forgotten only once the computer took it (2xx). False only when the computer could not be reached.
     */
    fun deliver(post: (String) -> Int?): Boolean {
        val body = synchronized(this) { load() } ?: return true
        val code = post(body) ?: return false
        // a newer disarm noted meanwhile still waits
        if (code in 200..299) synchronized(this) { if (load() == body) save(null) }
        return true
    }
}

/**
 * What waits while the agent is unreachable: at most [maxItems] and [maxBytes]; a new item pushes the oldest out (the
 * newest photo of an intruder matters more than the first). Thread-safe: the camera, the sensors and the sender share it.
 */
class SentryQueue<T>(private val maxItems: Int, private val maxBytes: Long, private val sizeOf: (T) -> Long) {
    private val items = ArrayDeque<T>()
    private var bytes = 0L
    var dropped = 0
        private set

    @Synchronized
    fun add(item: T): Boolean {
        val size = sizeOf(item)
        if (size > maxBytes) { dropped++; return false }
        items.addLast(item)
        bytes += size
        trim()
        return true
    }

    /** Puts an item that could not be sent back at the front; if the queue filled meanwhile, it is the one dropped. */
    @Synchronized
    fun putBack(item: T) {
        items.addFirst(item)
        bytes += sizeOf(item)
        trim()
    }

    @Synchronized
    fun poll(): T? = items.removeFirstOrNull()?.also { bytes -= sizeOf(it) }

    @Synchronized
    fun size(): Int = items.size

    @Synchronized
    fun bytes(): Long = bytes

    @Synchronized
    fun clear() { items.clear(); bytes = 0 }

    private fun trim() {
        while (items.size > maxItems || bytes > maxBytes) {
            val old = items.removeFirst()
            bytes -= sizeOf(old)
            dropped++
        }
    }
}

/** The photo the agent takes: a JPEG, longest side at most [MAX_SIDE], quality [QUALITY], at most [MAX_BYTES]. */
object SentryJpeg {
    const val MAX_SIDE = 1600
    const val QUALITY = 80
    /** The agent's limit is 1.5 MB; this stays under it whichever way a megabyte is counted. */
    const val MAX_BYTES = 1_500_000

    /** The size to encode at: the aspect ratio kept, never enlarged. */
    fun fit(width: Int, height: Int, maxSide: Int = MAX_SIDE): Pair<Int, Int> {
        require(width > 0 && height > 0)
        val longest = max(width, height)
        if (longest <= maxSide) return width to height
        val scale = maxSide.toDouble() / longest
        return max(1, Math.round(width * scale).toInt()) to max(1, Math.round(height * scale).toInt())
    }

    /** The power-of-two decode subsampling that keeps the decoded picture at least as large as [fit] needs. */
    fun sampleSize(width: Int, height: Int, maxSide: Int = MAX_SIDE): Int {
        var s = 1
        while (max(width, height) / (s * 2) >= maxSide) s *= 2
        return s
    }

    /** Qualities to try, best first, until the file fits [MAX_BYTES] (a busy scene at 80 can exceed it). */
    val QUALITIES = listOf(QUALITY, 70, 60, 50, 40)

    fun isJpeg(b: ByteArray): Boolean = b.size >= 3 && b[0] == 0xFF.toByte() && b[1] == 0xD8.toByte()

    fun acceptable(b: ByteArray): Boolean = isJpeg(b) && b.size <= MAX_BYTES
}
