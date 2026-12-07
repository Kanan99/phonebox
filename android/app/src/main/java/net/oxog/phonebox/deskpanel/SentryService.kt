package net.oxog.phonebox.deskpanel

import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.ServiceInfo
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Matrix
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.hardware.display.DisplayManager
import android.os.BatteryManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import android.util.Size
import android.view.Display
import android.view.Surface
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageCapture
import androidx.camera.core.ImageCaptureException
import androidx.camera.core.ImageProxy
import androidx.camera.core.UseCase
import androidx.camera.core.resolutionselector.AspectRatioStrategy
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.LifecycleRegistry
import java.io.ByteArrayOutputStream
import java.net.URLEncoder
import java.util.concurrent.Executor
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.max

/**
 * Sentry: the phone as a security camera and sensor for the computer it is paired with (docs/SENTRY.md).
 *
 * A foreground service of type camera. Android 14 only lets such a service start while the app is in the foreground, so
 * only MainActivity starts it, while the panel is on screen (the bridge's sentryArm / sentrySnapshot); once running it may
 * keep using the camera with the panel in the background. It runs in one of two modes:
 * - armed: the camera streams small frames for motion, and a photo goes to the computer on motion, on tamper (the
 *   accelerometer says the phone was moved) and when the computer asks for one; light, proximity and battery go along
 *   as events. The agent's state is polled every 10 s, so a disarm or a photo request from the computer arrives with the
 *   panel in the background too.
 * - one photo: the computer asked for a photo while Sentry was not armed; the camera opens, takes it, and the service
 *   stops again.
 * Everything goes through the app's AgentLink (USB, or Wi-Fi with this phone's own key), never a network path of its own.
 * What cannot be sent waits in small bounded queues and is retried. A disarm made on the phone is kept in the app's
 * preferences until the computer took it ([PendingDisarm]): the panel sends it too when no service runs any more, and
 * nothing is armed on the computer's word while it waits.
 */
class SentryService : Service(), LifecycleOwner, SensorEventListener {

    private enum class Mode { IDLE, ARMED, ONE_SHOT }

    /** CameraX binds to a lifecycle: this service's own, resumed from creation until onDestroy. Main thread only. */
    private val registry = LifecycleRegistry(this)
    override val lifecycle: Lifecycle get() = registry

    private val main = Handler(Looper.getMainLooper())
    private val mainExecutor = Executor { main.post(it) }
    /** Polls and uploads, one at a time; also builds the AgentLink (it reads preferences). */
    private val net = Executors.newSingleThreadExecutor()
    /** Camera frames and JPEG encoding; a frame that arrives meanwhile is dropped (KEEP_ONLY_LATEST). */
    private val cameraThread = Executors.newSingleThreadExecutor()
    /** Used on [net] only. */
    private var link: AgentLink? = null

    // main thread
    private var mode = Mode.IDLE
    private var settings = SentrySettings()
    private var armedAt = 0L
    private var provider: ProcessCameraProvider? = null
    private var imageCapture: ImageCapture? = null
    private var cameraBinding = false
    private var capturing = false
    /** One photo waiting for the camera (still binding, or busy with the previous one): a request outranks motion. */
    private var pendingShot: Shot? = null
    private var accelOn = false
    private var batteryReceiver: BroadcastReceiver? = null

    // camera thread
    private val motion = MotionDetector()
    private var lastFrameAt = 0L
    private var luma = ByteArray(0)

    // main thread (sensor callbacks arrive there)
    private val tamper = TamperDetector()
    private val lightThrottle = SensorThrottle.light()
    private val batteryThrottle = SensorThrottle.battery()
    private val proximityThrottle = SensorThrottle.proximity()
    /** "plugged in" or "on battery", for a battery reading sent when its interval is over. */
    private var batteryDetail: String? = null

    private val sensors by lazy { getSystemService(Context.SENSOR_SERVICE) as SensorManager? }
    private val drainScheduled = AtomicBoolean(false)

    private class Shot(val reason: String, val id: String)

    /** A computer chosen, paired or forgotten in the panel: the next request goes to the computer the panel uses now. */
    private val pairingChanged = SharedPreferences.OnSharedPreferenceChangeListener { _, _ ->
        onNet { link?.close(); link = AgentLink(applicationContext) }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        registry.currentState = Lifecycle.State.RESUMED
        instance = this
        running = true
        lastError = null
        onNet { link = AgentLink(applicationContext) }
        getSharedPreferences(AgentLink.PAIRING_PREFS, Context.MODE_PRIVATE).registerOnSharedPreferenceChangeListener(pairingChanged)
        changed()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action
        // the notification's Disarm button starts us without the foreground promise: nothing to show, only to stop
        if (action == ACTION_DISARM) {
            if (mode == Mode.ARMED) disarm(DISARMED_ON_PHONE, tellAgent = true) else if (mode == Mode.IDLE) stopSelf()
            return START_NOT_STICKY
        }
        // restarted by Android after the process died: a camera service may not start from the background, so stay down
        if (intent == null || (action != ACTION_ARM && action != ACTION_SNAPSHOT)) {
            if (mode == Mode.IDLE) stopSelf()
            return START_NOT_STICKY
        }
        try {
            goForeground(if (action == ACTION_ARM || mode == Mode.ARMED) Mode.ARMED else Mode.ONE_SHOT)
        } catch (e: Exception) {
            // Android 14 refuses a camera service without the camera permission or from the background
            Log.w(TAG, "Sentry could not start: $e")
            lastError = e.javaClass.simpleName
            // the computer was told to arm (the panel asks it first): it must not go on showing this phone as armed with
            // nothing watching; onDestroy sends it
            if (action == ACTION_ARM && mode != Mode.ARMED) noteDisarmed(this, "could not start: ${e.javaClass.simpleName}")
            else if (action == ACTION_SNAPSHOT) noteError("photo could not start: ${e.javaClass.simpleName}")
            if (mode == Mode.IDLE) stopSelf()
            return START_NOT_STICKY
        }
        when (action) {
            ACTION_ARM -> arm(SentrySettings.parse(intent.getStringExtra(EXTRA_SETTINGS)) ?: settings)
            ACTION_SNAPSHOT -> snapshot(intent.getStringExtra(EXTRA_ID) ?: "")
        }
        return START_NOT_STICKY
    }

    // ------------------------------------------------------------------------------------------------ arm / disarm

    private fun arm(s: SentrySettings) {
        val before = settings
        settings = s
        onCamera { motion.configure(s) }
        if (mode == Mode.ARMED) {
            applySettings(before)
            return
        }
        val wasIdle = mode == Mode.IDLE
        mode = Mode.ARMED
        armed = true
        armedAt = SystemClock.elapsedRealtime()
        if (!wasIdle) showNotification(Mode.ARMED) // a running photo-only service now says it is armed
        tamper.reset()
        lightThrottle.reset(); batteryThrottle.reset(); proximityThrottle.reset()
        startSensors()
        enqueueEvent("armed", detail = "camera: ${s.camera}")
        // a photo-only session has the capture bound without frames: bind again with the analysis
        if (wasIdle || !cameraBinding) bindCamera()
        main.removeCallbacks(pollTick)
        main.postDelayed(pollTick, POLL_MS)
        changed()
    }

    /** Settings from the computer while armed: thresholds at once, the camera rebound only when the side changed. */
    private fun applySettings(before: SentrySettings) {
        if (before.tamperAlert != settings.tamperAlert) { stopAccel(); if (settings.tamperAlert) startAccel() }
        if (before.camera != settings.camera && !cameraBinding) bindCamera()
    }

    private fun disarm(detail: String?, tellAgent: Boolean) {
        if (mode == Mode.ARMED && tellAgent) noteDisarmed(this, detail)
        mode = Mode.IDLE
        armed = false
        pendingShot = null
        main.removeCallbacks(pollTick)
        main.removeCallbacks(sensorFlush)
        stopSensors()
        unbindCamera()
        changed()
        stopSelf() // onDestroy sends what is queued (the disarmed event) on its way out
    }

    // ------------------------------------------------------------------------------------------------ photos

    private fun snapshot(id: String) {
        // already taken (the poll and the panel's push both saw it); a service started only for it has nothing to do
        if (id.isNotEmpty() && !claimRequest(id)) { if (mode == Mode.IDLE) stopSelf(); return }
        if (mode == Mode.IDLE) {
            mode = Mode.ONE_SHOT
            pendingShot = Shot("request", id)
            bindCamera()
            // nothing came of it (no camera answer): don't leave a camera service hanging around
            main.postDelayed(oneShotTimeout, ONE_SHOT_TIMEOUT_MS)
            changed()
            return
        }
        shoot(Shot("request", id))
    }

    private val oneShotTimeout = Runnable { if (mode == Mode.ONE_SHOT) finishOneShot() }

    private fun shoot(shot: Shot) {
        val capture = imageCapture
        if (capture == null || capturing) {
            if (pendingShot == null || shot.reason == "request") pendingShot = shot
            return
        }
        capturing = true
        // the display may have turned since the camera was bound (a panel turned the other way up): read it now, or the
        // photo comes out upside down
        capture.targetRotation = displayRotation()
        capture.takePicture(cameraThread, object : ImageCapture.OnImageCapturedCallback() {
            override fun onCaptureSuccess(image: ImageProxy) {
                val jpeg = try { encode(image) } catch (e: Throwable) {
                    Log.w(TAG, "Sentry photo could not be encoded: $e"); null
                } finally { image.close() }
                main.post { captured(shot, jpeg, if (jpeg == null) "photo could not be encoded" else null) }
            }

            override fun onError(exception: ImageCaptureException) {
                main.post { captured(shot, null, "photo failed: ${exception.imageCaptureError}") }
            }
        })
    }

    private fun captured(shot: Shot, jpeg: ByteArray?, problem: String?) {
        capturing = false
        if (mode == Mode.IDLE) return
        if (jpeg != null) {
            snapshots.add(Outgoing.Snapshot(shot.reason, shot.id, jpeg))
            drain()
        } else enqueueEvent("error", detail = problem)
        val next = pendingShot
        pendingShot = null
        when {
            next != null -> shoot(next)
            mode == Mode.ONE_SHOT -> finishOneShot()
        }
    }

    private fun finishOneShot() {
        main.removeCallbacks(oneShotTimeout)
        mode = Mode.IDLE
        unbindCamera()
        changed()
        stopSelf()
    }

    // ------------------------------------------------------------------------------------------------ camera

    private fun bindCamera() {
        cameraBinding = true
        val future = try { ProcessCameraProvider.getInstance(this) } catch (e: Exception) {
            cameraBinding = false
            cameraFailed(e)
            return
        }
        future.addListener({
            cameraBinding = false
            if (mode == Mode.IDLE || registry.currentState == Lifecycle.State.DESTROYED) return@addListener
            try {
                val p = future.get()
                provider = p
                p.unbindAll()
                imageCapture = null
                val selector = chooseCamera(p)
                val rotation = displayRotation()
                val capture = ImageCapture.Builder()
                    .setCaptureMode(ImageCapture.CAPTURE_MODE_MINIMIZE_LATENCY) // a moving intruder, not a portrait
                    .setJpegQuality(SentryJpeg.QUALITY)
                    .setTargetRotation(rotation)
                    .setResolutionSelector(selector4x3(Size(SentryJpeg.MAX_SIDE, SentryJpeg.MAX_SIDE * 3 / 4),
                        ResolutionStrategy.FALLBACK_RULE_CLOSEST_LOWER_THEN_HIGHER))
                    .build()
                val useCases = mutableListOf<UseCase>(capture)
                if (mode == Mode.ARMED) {
                    val analysis = ImageAnalysis.Builder()
                        .setResolutionSelector(selector4x3(Size(320, 240), ResolutionStrategy.FALLBACK_RULE_CLOSEST_HIGHER_THEN_LOWER))
                        .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                        .build()
                    analysis.setAnalyzer(cameraThread) { analyze(it) }
                    useCases += analysis
                }
                p.bindToLifecycle(this, selector, *useCases.toTypedArray())
                imageCapture = capture
                cameraOk = true
                onCamera { motion.reset() } // a new picture: learn its background again
                changed()
                pendingShot?.let { shot ->
                    pendingShot = null
                    // a camera opened just for this photo needs a moment for its exposure to settle
                    if (mode == Mode.ONE_SHOT) main.postDelayed({ if (mode != Mode.IDLE) shoot(shot) }, SETTLE_MS) else shoot(shot)
                }
            } catch (e: Exception) {
                cameraFailed(e)
            }
        }, mainExecutor)
    }

    private fun selector4x3(size: Size, rule: Int) = ResolutionSelector.Builder()
        .setAspectRatioStrategy(AspectRatioStrategy.RATIO_4_3_FALLBACK_AUTO_STRATEGY)
        .setResolutionStrategy(ResolutionStrategy(size, rule))
        .build()

    /** The side asked for when the phone has it, otherwise whichever camera it has. */
    private fun chooseCamera(p: ProcessCameraProvider): CameraSelector {
        fun has(s: CameraSelector) = try { p.hasCamera(s) } catch (_: Exception) { false }
        val front = CameraSelector.DEFAULT_FRONT_CAMERA
        val back = CameraSelector.DEFAULT_BACK_CAMERA
        return when {
            settings.camera == "front" && has(front) -> front
            has(back) -> back
            has(front) -> front
            else -> throw IllegalStateException("no camera")
        }
    }

    private fun cameraFailed(e: Exception) {
        Log.w(TAG, "Sentry camera unavailable: $e")
        cameraOk = false
        imageCapture = null
        lastError = "camera: ${e.javaClass.simpleName}"
        // armed without a camera still watches the sensors (tamper, light); a photo-only start has nothing left to do
        enqueueEvent("error", detail = "camera unavailable: ${e.message ?: e.javaClass.simpleName}")
        changed()
        if (mode == Mode.ONE_SHOT) finishOneShot()
    }

    private fun unbindCamera() {
        try { provider?.unbindAll() } catch (_: Exception) {}
        imageCapture = null
        capturing = false
    }

    @Suppress("DEPRECATION")
    private fun displayRotation(): Int = try {
        (getSystemService(Context.DISPLAY_SERVICE) as DisplayManager).getDisplay(Display.DEFAULT_DISPLAY)?.rotation ?: Surface.ROTATION_0
    } catch (_: Exception) { Surface.ROTATION_0 }

    /** Camera thread. About 4 frames a second are enough to see someone walk in, and cost a fraction of 30. */
    private fun analyze(image: ImageProxy) {
        try {
            val now = SystemClock.elapsedRealtime()
            if (now - lastFrameAt < FRAME_MS) return
            lastFrameAt = now
            val plane = image.planes[0]
            val buffer = plane.buffer
            buffer.rewind()
            val n = buffer.remaining()
            if (luma.size < n) luma = ByteArray(n)
            buffer.get(luma, 0, n)
            val r = motion.analyze(luma, image.width, image.height, plane.rowStride, plane.pixelStride, now)
            if (r.motion) main.post { onMotion(r.fraction) }
        } catch (e: Exception) {
            Log.w(TAG, "Sentry frame skipped: $e")
        } finally {
            image.close()
        }
    }

    private fun onMotion(fraction: Double) {
        if (mode != Mode.ARMED) return
        enqueueEvent("motion", value = fraction)
        if (settings.snapshotOnMotion) shoot(Shot("motion", ""))
    }

    /** Camera thread: the captured JPEG turned upright, at most 1600 px on its longest side and 1.5 MB. */
    private fun encode(image: ImageProxy): ByteArray? {
        val buffer = image.planes[0].buffer
        buffer.rewind()
        val raw = ByteArray(buffer.remaining())
        buffer.get(raw)
        return Companion.encode(raw, image.imageInfo.rotationDegrees)
    }

    private fun onCamera(task: () -> Unit) {
        try { cameraThread.execute(task) } catch (_: RejectedExecutionException) {}
    }

    // ------------------------------------------------------------------------------------------------ sensors

    private fun startSensors() {
        val sm = sensors
        if (sm != null) {
            if (settings.tamperAlert) startAccel()
            sm.getDefaultSensor(Sensor.TYPE_LIGHT)?.let { sm.registerListener(this, it, SensorManager.SENSOR_DELAY_NORMAL) }
            sm.getDefaultSensor(Sensor.TYPE_PROXIMITY)?.let { sm.registerListener(this, it, SensorManager.SENSOR_DELAY_NORMAL) }
        }
        if (batteryReceiver == null) {
            val r = object : BroadcastReceiver() {
                override fun onReceive(context: Context?, intent: Intent?) = onBattery(intent)
            }
            batteryReceiver = r
            val filter = IntentFilter(Intent.ACTION_BATTERY_CHANGED)
            val sticky = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) registerReceiver(r, filter, Context.RECEIVER_NOT_EXPORTED)
                else registerReceiver(r, filter)
            onBattery(sticky)
        }
    }

    private fun startAccel() {
        val sm = sensors ?: return
        val accel = sm.getDefaultSensor(Sensor.TYPE_ACCELEROMETER) ?: return
        tamper.reset()
        // about 15 readings a second: enough for a 400 ms debounce without keeping the CPU busy
        accelOn = sm.registerListener(this, accel, SensorManager.SENSOR_DELAY_UI)
    }

    private fun stopAccel() {
        val sm = sensors ?: return
        if (!accelOn) return
        sm.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)?.let { sm.unregisterListener(this, it) }
        accelOn = false
    }

    private fun stopSensors() {
        sensors?.unregisterListener(this)
        accelOn = false
        batteryReceiver?.let { runCatching { unregisterReceiver(it) } }
        batteryReceiver = null
    }

    override fun onSensorChanged(e: SensorEvent) {
        if (mode != Mode.ARMED) return
        val now = SystemClock.elapsedRealtime()
        when (e.sensor.type) {
            Sensor.TYPE_ACCELEROMETER -> if (settings.tamperAlert && tamper.feed(e.values[0], e.values[1], e.values[2], now)) {
                enqueueEvent("tamper", value = tamper.deviation.toDouble())
                shoot(Shot("tamper", ""))
            }
            Sensor.TYPE_LIGHT -> {
                val lux = e.values[0].toDouble()
                if (!lux.isFinite()) return
                if (lightThrottle.offer(lux, now)) enqueueEvent("light", value = lux) else scheduleSensorFlush(now)
            }
            Sensor.TYPE_PROXIMITY -> {
                val near = if (e.values[0] < minOf(5f, e.sensor.maximumRange)) 1.0 else 0.0
                if (proximityThrottle.offer(near, now)) enqueueEvent("proximity", value = near) else scheduleSensorFlush(now)
            }
        }
    }

    /** A reading held back by its throttle goes when the throttle's interval is over (see [SensorThrottle]). */
    private val sensorFlush = Runnable { flushSensors() }

    private fun flushSensors() {
        if (mode != Mode.ARMED) return
        val now = SystemClock.elapsedRealtime()
        lightThrottle.flush(now)?.let { enqueueEvent("light", value = it) }
        proximityThrottle.flush(now)?.let { enqueueEvent("proximity", value = it) }
        batteryThrottle.flush(now)?.let { enqueueEvent("battery", value = it, detail = batteryDetail) }
        scheduleSensorFlush(now)
    }

    private fun scheduleSensorFlush(now: Long) {
        val due = listOfNotNull(lightThrottle.dueIn(now), proximityThrottle.dueIn(now), batteryThrottle.dueIn(now)).minOrNull() ?: return
        main.removeCallbacks(sensorFlush)
        main.postDelayed(sensorFlush, due)
    }

    override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) {}

    private fun onBattery(i: Intent?) {
        if (i == null || mode != Mode.ARMED) return
        val level = i.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = i.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
        if (level < 0 || scale <= 0) return
        val percent = (level * 100 / scale).toDouble()
        val plugged = i.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
        batteryDetail = if (plugged) "plugged in" else "on battery"
        val now = SystemClock.elapsedRealtime()
        if (batteryThrottle.offer(percent, now)) enqueueEvent("battery", value = percent, detail = batteryDetail)
        else scheduleSensorFlush(now)
    }

    // ------------------------------------------------------------------------------------------------ the agent

    /** Every 10 s while armed: the computer may have disarmed, changed the settings or asked for a photo. */
    private val pollTick = object : Runnable {
        override fun run() {
            if (mode != Mode.ARMED) return
            poll()
            main.postDelayed(this, POLL_MS)
        }
    }

    private fun poll() {
        val base = settings
        onNet {
            val l = link ?: return@onNet
            val reply = try { l.request("GET", "/api/sentry/state") } catch (_: Exception) { null }
            val code = reply?.code ?: 503
            val text = try { reply?.body?.use { it.readBytes().take(16_384).toByteArray().toString(Charsets.UTF_8) } } catch (_: Exception) { null }
            val state = if (code in 200..299 && text != null) SentryState.parse(text, base) else null
            main.post { onState(code, state) }
            drainNow(applicationContext, l) // anything that waited for the computer goes now that it may answer again
        }
    }

    private fun onState(code: Int, state: SentryState?) {
        if (mode != Mode.ARMED) return
        if (code == 403 || code == 404) {
            // the computer does not offer Sentry to this phone (an older agent, or the shared key): stop instead of
            // keeping a camera open that nobody receives
            lastError = "the computer refused Sentry (HTTP $code)"
            disarm(lastError, tellAgent = false)
            return
        }
        if (state == null) return // unreachable or a bad answer: stay armed, the queue keeps what happens
        if (!state.enabled || !state.armed) {
            // just armed from the panel: the computer's own arm may not have landed when the first poll went out
            if (SystemClock.elapsedRealtime() - armedAt < ARM_GRACE_MS) return
            disarm(if (!state.enabled) "Sentry is off on the computer" else "disarmed on the computer", tellAgent = true)
            return
        }
        val before = settings
        settings = state.settings
        val s = state.settings
        onCamera { motion.configure(s) }
        applySettings(before)
        state.snapshotRequest?.let { if (claimRequest(it)) shoot(Shot("request", it)) }
    }

    private fun enqueueEvent(type: String, value: Double? = null, detail: String? = null) {
        val item = Outgoing.Event(SentryEvents.json(type, System.currentTimeMillis(), value, detail))
        // a reading only matters as the latest of its kind: it replaces the one before instead of pushing alerts out of the queue
        if (type in SENSOR_TYPES) readings.put(type, item) else events.add(item)
        drain()
    }

    /** Sends what waits, on the network thread. A request made while one drain runs schedules one more after it. */
    private fun drain() {
        if (!drainScheduled.compareAndSet(false, true)) return
        val queued = onNet {
            drainScheduled.set(false)
            link?.let { drainNow(applicationContext, it) }
        }
        if (!queued) drainScheduled.set(false)
    }

    private fun onNet(task: () -> Unit): Boolean = try { net.execute(task); true } catch (_: RejectedExecutionException) { false }

    override fun onDestroy() {
        getSharedPreferences(AgentLink.PAIRING_PREFS, Context.MODE_PRIVATE).unregisterOnSharedPreferenceChangeListener(pairingChanged)
        if (mode == Mode.ARMED) noteDisarmed(this, "stopped by Android")
        mode = Mode.IDLE
        main.removeCallbacksAndMessages(null)
        stopSensors()
        unbindCamera()
        registry.currentState = Lifecycle.State.DESTROYED
        instance = null
        running = false
        armed = false
        // what is queued (the disarm, the last photo) still goes out, then the link's threads are freed; what the computer
        // did not take waits for the next session, or for the panel (flush)
        val app = applicationContext
        onNet { link?.let { drainNow(app, it); it.close() }; link = null }
        net.shutdown()
        cameraThread.shutdown()
        changed()
        super.onDestroy()
    }

    // ------------------------------------------------------------------------------------------------ notification

    private fun goForeground(m: Mode) {
        val n = notification(m)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) startForeground(NOTIFICATION_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA)
        else startForeground(NOTIFICATION_ID, n)
    }

    /** A new text for the notification of a service already in the foreground: no second startForeground, which Android 14
     *  checks against the while-in-use rules again. */
    private fun showNotification(m: Mode) {
        try { (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).notify(NOTIFICATION_ID, notification(m)) } catch (_: Exception) {}
    }

    private fun notification(m: Mode): Notification {
        val immutable = if (Build.VERSION.SDK_INT >= 23) PendingIntent.FLAG_IMMUTABLE else 0
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), immutable or PendingIntent.FLAG_UPDATE_CURRENT)
        val builder = if (Build.VERSION.SDK_INT >= 26) {
            val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            manager.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.sentry_channel), NotificationManager.IMPORTANCE_LOW))
            Notification.Builder(this, CHANNEL)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this).setPriority(Notification.PRIORITY_LOW)
        }
        if (m == Mode.ARMED) {
            val stop = PendingIntent.getService(this, 1, Intent(this, SentryService::class.java).setAction(ACTION_DISARM),
                immutable or PendingIntent.FLAG_UPDATE_CURRENT)
            @Suppress("DEPRECATION") // the Icon-based Action builder is API 23, the app installs on 21
            builder.addAction(R.drawable.ic_tile, getString(R.string.sentry_disarm), stop)
            builder.setContentText(getString(R.string.sentry_armed_text))
        }
        return builder.setSmallIcon(R.drawable.ic_tile)
            .setContentTitle(getString(if (m == Mode.ARMED) R.string.sentry_armed else R.string.sentry_photo))
            .setContentIntent(open)
            .setOngoing(true)
            .build()
    }

    private fun changed() {
        val listener = onChange ?: return
        main.post { listener() }
    }

    // ------------------------------------------------------------------------------------------------ outgoing

    sealed class Outgoing {
        var attempts = 0
        abstract val size: Long

        class Event(val body: String) : Outgoing() {
            override val size: Long get() = body.length.toLong()
        }

        class Snapshot(val reason: String, val id: String, val jpeg: ByteArray) : Outgoing() {
            override val size: Long get() = jpeg.size.toLong()
        }
    }

    companion object {
        private const val TAG = "PhoneBox"
        private const val CHANNEL = "sentry"
        private const val NOTIFICATION_ID = 8
        const val ACTION_ARM = "net.oxog.phonebox.deskpanel.SENTRY_ARM"
        const val ACTION_SNAPSHOT = "net.oxog.phonebox.deskpanel.SENTRY_SNAPSHOT"
        const val ACTION_DISARM = "net.oxog.phonebox.deskpanel.SENTRY_DISARM"
        private const val EXTRA_SETTINGS = "settings"
        private const val EXTRA_ID = "id"
        const val POLL_MS = 10_000L
        private const val FRAME_MS = 250L
        private const val ARM_GRACE_MS = 15_000L
        private const val SETTLE_MS = 1_200L
        private const val ONE_SHOT_TIMEOUT_MS = 30_000L
        private const val MAX_ATTEMPTS = 5
        const val DISARMED_ON_PHONE = "disarmed on the phone"
        private val SENSOR_TYPES = setOf("light", "proximity", "battery")
        private const val PREFS = "sentry"
        private const val PENDING_DISARM = "pending-disarm"

        @Volatile var running = false
            private set
        @Volatile var armed = false
            private set
        @Volatile var cameraOk = true
            private set
        @Volatile var lastError: String? = null
            private set
        /** Told (on the main thread) when running, armed or the camera changes: the panel shows it. */
        @Volatile var onChange: (() -> Unit)? = null

        /** The running service; main thread only. */
        private var instance: SentryService? = null

        /**
         * Waiting for the computer: a few dozen events and three photos. Process-wide, so a photo taken in a photo-only
         * session that ended before the computer answered goes with the next session.
         */
        private val events = SentryQueue<Outgoing>(50, 64_000) { it.size }
        private val snapshots = SentryQueue<Outgoing>(3, 4_500_000) { it.size }
        private val readings = SentryLatest<Outgoing>()
        /** One sender at a time: the service's and the panel's ([flush]) would otherwise reorder what they share. */
        private val drainLock = Any()

        @Volatile private var pendingStore: PendingDisarm? = null

        /** The disarm waiting for the computer, in the app's preferences (see [PendingDisarm]). */
        private fun pending(context: Context): PendingDisarm = pendingStore ?: synchronized(this) {
            pendingStore ?: context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE).let { prefs ->
                PendingDisarm({ prefs.getString(PENDING_DISARM, null) }, { v ->
                    val edit = prefs.edit()
                    if (v == null) edit.remove(PENDING_DISARM) else edit.putString(PENDING_DISARM, v)
                    edit.apply()
                })
            }.also { pendingStore = it }
        }

        /** True while a disarm made on this phone has not reached the computer: nothing is armed until it did. */
        fun disarmWaiting(context: Context): Boolean = pending(context).waiting

        /** This phone stopped watching, or never started although the computer was told to arm: kept until the computer takes it. */
        fun noteDisarmed(context: Context, detail: String?) =
            pending(context).note(SentryEvents.json("disarmed", System.currentTimeMillis(), null, detail))

        /** A problem for the computer's log, sent with the next drain (a photo that could not start, say). */
        fun noteError(detail: String) {
            events.add(Outgoing.Event(SentryEvents.json("error", System.currentTimeMillis(), null, detail)))
        }

        /**
         * Sends what waits for the computer over [link], from the panel (MainActivity) when the service is not there to:
         * a disarm made on the phone first of all. Any thread but the main one.
         */
        fun flush(context: Context, link: AgentLink) = drainNow(context, link)

        /** Snapshot requests already taken (the poll and the panel's push both report a request until it is answered). */
        private val claimed = LinkedHashSet<String>()

        @Synchronized
        private fun claimRequest(id: String): Boolean {
            if (id in claimed) return false
            claimed.add(id)
            while (claimed.size > 16) claimed.remove(claimed.first())
            return true
        }

        /**
         * Arm, or apply new settings to an armed service. Main thread; [activity] must be on screen (Android 14). False
         * when nothing was armed: a disarm still waits for the computer (send it first, see [flush]), or Android refused
         * the start (noted for the computer then).
         */
        fun arm(activity: Activity, s: SentrySettings): Boolean {
            if (disarmWaiting(activity)) return false
            instance?.let { it.arm(s); return true }
            return start(activity, Intent(activity, SentryService::class.java).setAction(ACTION_ARM).putExtra(EXTRA_SETTINGS, s.json().toString()))
        }

        /** Take one photo: with the armed camera, or a photo-only start. Main thread. False when Android refused the start. */
        fun snapshot(activity: Activity, id: String): Boolean {
            instance?.let { it.snapshot(id); return true }
            return start(activity, Intent(activity, SentryService::class.java).setAction(ACTION_SNAPSHOT).putExtra(EXTRA_ID, id))
        }

        /** Main thread. Stopping needs no foreground. */
        fun disarm(detail: String) {
            val s = instance ?: return
            if (s.mode == Mode.ARMED) s.disarm(detail, tellAgent = true)
        }

        /** False when Android refused the start; an arm refused so is noted for the computer, which was told to arm. */
        private fun start(context: Context, intent: Intent): Boolean {
            try {
                if (Build.VERSION.SDK_INT >= 26) context.startForegroundService(intent) else context.startService(intent)
                return true
            } catch (e: Exception) {
                // Android 12+ refuses a foreground start from the background
                Log.w(TAG, "Sentry could not start: $e")
                lastError = e.javaClass.simpleName
                if (intent.action == ACTION_ARM) noteDisarmed(context, "could not start: ${e.javaClass.simpleName}")
                else noteError("photo could not start: ${e.javaClass.simpleName}")
                return false
            }
        }

        /**
         * Network thread. The alerts first, in the order they happened (all before a waiting disarm, since arming waits
         * for it), then the disarm, the latest readings and the photos. Stops when the computer cannot be reached, and at
         * the first item it did not take for a reason that may pass.
         */
        private fun drainNow(context: Context, link: AgentLink) = synchronized(drainLock) {
            if (!drainQueue(link, events)) return@synchronized
            if (!pending(context).deliver { body -> status(post(link, Outgoing.Event(body))) }) return@synchronized
            while (true) {
                val (type, item) = readings.poll() ?: break
                if (!send(link, item)) { readings.putBack(type, item); return@synchronized }
            }
            drainQueue(link, snapshots)
        }

        private fun drainQueue(link: AgentLink, queue: SentryQueue<Outgoing>): Boolean {
            while (true) {
                val item = queue.poll() ?: return true
                if (!send(link, item)) { queue.putBack(item); return false }
            }
        }

        private fun post(link: AgentLink, item: Outgoing): AgentLink.Reply? {
            val reply = try {
                when (item) {
                    is Outgoing.Event -> link.request("POST", "/api/sentry/event", item.body.toByteArray(), "application/json")
                    is Outgoing.Snapshot -> link.request("POST",
                        "/api/sentry/snapshot?reason=${item.reason}&id=${URLEncoder.encode(item.id, "UTF-8")}", item.jpeg, "image/jpeg")
                }
            } catch (_: Exception) { null }
            try { reply?.body?.close() } catch (_: Exception) {}
            return reply
        }

        /** The reply's status, or null when there was no route to the computer at all (no reply, or the link's own 503). */
        private fun status(reply: AgentLink.Reply?): Int? =
            if (reply == null || (reply.code == 503 && !reply.transportUnknown)) null else reply.code

        /** True when [item] is done with: taken, or refused for good (it would be refused again), or tried too often. */
        private fun send(link: AgentLink, item: Outgoing): Boolean {
            // no route to the computer at all: keep it for when it answers again, without counting the try
            val code = status(post(link, item)) ?: return false
            if (code in 200..299) return true
            // a 4xx other than a timeout or a rate limit will not change on a retry
            if (code in 400..499 && code != 408 && code != 429) {
                Log.w(TAG, "Sentry upload refused: HTTP $code")
                return true
            }
            item.attempts++
            return item.attempts >= MAX_ATTEMPTS
        }

        /** The captured JPEG upright, longest side at most 1600 px, at most 1.5 MB; null if it cannot be read. */
        internal fun encode(raw: ByteArray, rotation: Int): ByteArray? {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeByteArray(raw, 0, raw.size, bounds)
            val w = bounds.outWidth
            val h = bounds.outHeight
            if (w <= 0 || h <= 0) return null
            // already upright and small enough: sent as the camera made it, without a second compression
            if (rotation == 0 && max(w, h) <= SentryJpeg.MAX_SIDE && SentryJpeg.acceptable(raw)) return raw
            val decoded = BitmapFactory.decodeByteArray(raw, 0, raw.size,
                BitmapFactory.Options().apply { inSampleSize = SentryJpeg.sampleSize(w, h) }) ?: return null
            val (tw, th) = SentryJpeg.fit(decoded.width, decoded.height)
            val m = Matrix()
            m.postScale(tw.toFloat() / decoded.width, th.toFloat() / decoded.height)
            if (rotation != 0) m.postRotate(rotation.toFloat())
            val upright = Bitmap.createBitmap(decoded, 0, 0, decoded.width, decoded.height, m, true)
            if (upright !== decoded) decoded.recycle()
            try {
                for (q in SentryJpeg.QUALITIES) {
                    val out = ByteArrayOutputStream()
                    upright.compress(Bitmap.CompressFormat.JPEG, q, out)
                    val bytes = out.toByteArray()
                    if (SentryJpeg.acceptable(bytes)) return bytes
                }
                return null
            } finally {
                upright.recycle()
            }
        }
    }
}
