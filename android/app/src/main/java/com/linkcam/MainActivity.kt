package com.linkcam

import android.Manifest
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.view.PreviewView
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions

class MainActivity : ComponentActivity() {
    private var service by mutableStateOf<StreamingService?>(null)
    private var permissionsMissing by mutableStateOf(false)
    private var previewView: PreviewView? = null
    private var bound = false

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, binder: IBinder?) {
            service = (binder as StreamingService.LocalBinder).service
            previewView?.let { service?.attachPreview(it.surfaceProvider) }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            service = null
        }
    }

    private val permissionLauncher = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        startStreamingService()
    }

    private val scanLauncher = registerForActivityResult(ScanContract()) { result ->
        service?.resumeCamera()
        val text = result.contents ?: return@registerForActivityResult
        PairingStore.get(this).addFromQr(text)
            .onSuccess { Toast.makeText(this, "Paired with ${it.name}. Click Connect on the PC.", Toast.LENGTH_LONG).show() }
            .onFailure { Toast.makeText(this, it.message, Toast.LENGTH_LONG).show() }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContent {
            MaterialTheme(colorScheme = darkColorScheme()) {
                Surface(modifier = Modifier.fillMaxSize()) {
                    Screen()
                }
            }
        }
        val needed = mutableListOf(Manifest.permission.CAMERA, Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 33) needed += Manifest.permission.POST_NOTIFICATIONS
        permissionLauncher.launch(needed.toTypedArray())
    }

    override fun onStart() {
        super.onStart()
        previewView?.let { service?.attachPreview(it.surfaceProvider) }
    }

    override fun onStop() {
        service?.attachPreview(null) // keep streaming, stop drawing the on-screen preview
        super.onStop()
    }

    override fun onDestroy() {
        if (bound) unbindService(connection)
        super.onDestroy()
    }

    private fun startStreamingService() {
        val camera = ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
        permissionsMissing = !camera
        if (!camera) return
        val intent = Intent(this, StreamingService::class.java)
        ContextCompat.startForegroundService(this, intent)
        bound = bindService(intent, connection, Context.BIND_AUTO_CREATE)
    }

    private fun startScan() {
        service?.pauseCamera()
        scanLauncher.launch(
            ScanOptions()
                .setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                .setPrompt("Scan the QR code shown in LinkCam on your PC")
                .setBeepEnabled(false)
                .setOrientationLocked(false)
        )
    }

    private fun stopEverything() {
        if (bound) {
            unbindService(connection)
            bound = false
        }
        startService(Intent(this, StreamingService::class.java).setAction(StreamingService.ACTION_STOP))
        service = null
        finish()
    }

    @Composable
    private fun Screen() {
        val svc = service
        val state by (svc?.state ?: kotlinx.coroutines.flow.MutableStateFlow(UiState())).collectAsState()
        val pcs by PairingStore.get(this).pcs.collectAsState()

        Column(
            modifier = Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Text("LinkCam", fontSize = 28.sp, style = MaterialTheme.typography.headlineMedium)

            if (permissionsMissing) {
                Text("Camera permission is needed. Enable it in Settings › Apps › LinkCam › Permissions.", color = Color(0xFFFF8A80))
            }

            AndroidView(
                factory = { ctx ->
                    PreviewView(ctx).also {
                        it.implementationMode = PreviewView.ImplementationMode.COMPATIBLE
                        previewView = it
                        service?.attachPreview(it.surfaceProvider)
                    }
                },
                modifier = Modifier
                    .fillMaxWidth()
                    .aspectRatio(3f / 4f)
                    .clip(RoundedCornerShape(12.dp)),
            )

            Card(modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    val pc = state.connectedPc
                    if (pc != null) {
                        Text("● Streaming to $pc", color = Color(0xFF69F0AE), fontSize = 17.sp)
                        if (state.stats.isNotEmpty()) Text(state.stats, fontSize = 13.sp)
                        TextButton(onClick = { svc?.disconnectPc() }) { Text("Disconnect") }
                    } else {
                        Text("Waiting for your PC…", fontSize = 17.sp)
                        Text(
                            state.address?.let { "Wi-Fi address: $it  ·  port ${LinkCamProtocol.PORT}" }
                                ?: "Not on Wi-Fi — join the same Wi-Fi as your PC, or use USB (adb).",
                            fontSize = 13.sp,
                        )
                        Text(state.serverStatus, fontSize = 13.sp)
                    }
                    if (state.thermal == "serious" || state.thermal == "critical") {
                        Text("Phone is hot — quality reduced to protect it.", color = Color(0xFFFFB74D), fontSize = 13.sp)
                    }
                    state.message?.let { Text(it, color = Color(0xFFFFB74D), fontSize = 13.sp) }
                }
            }

            Card(modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text("Camera", style = MaterialTheme.typography.titleMedium)
                    ChipRow("Lens", listOf("back" to "Back", "front" to "Front"), state.lens) { svc?.setLens(it) }
                    ChipRow("Resolution", listOf("720p" to "720p", "1080p" to "1080p"), state.resolution) { svc?.setResolution(it) }
                    ChipRow("Frame rate", listOf("15" to "15", "24" to "24", "30" to "30"), state.fps.toString()) { svc?.setFps(it.toInt()) }
                    ChipRow(
                        "Max bitrate",
                        listOf("0" to "Auto", "4000" to "4", "8000" to "8", "16000" to "16 Mbps"),
                        state.maxBitrateKbps.toString(),
                    ) { svc?.setMaxBitrate(it.toInt()) }
                    SwitchRow("Microphone", state.mic) { svc?.setMic(it) }
                    if (state.hasTorch) SwitchRow("Torch", state.torch) { svc?.setTorch(it) }
                }
            }

            Card(modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text("Paired computers", style = MaterialTheme.typography.titleMedium)
                    if (pcs.isEmpty()) Text("None yet.", fontSize = 13.sp)
                    pcs.forEach { pc ->
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(pc.name, modifier = Modifier.weight(1f))
                            TextButton(onClick = { PairingStore.get(this@MainActivity).remove(pc.id) }) { Text("Remove") }
                        }
                    }
                    Button(onClick = { startScan() }) { Text("Pair with a PC (scan QR)") }
                    Text(
                        "On the PC, open LinkCam and click “Pair a phone…”. Only paired PCs can connect; video and audio are encrypted.",
                        fontSize = 12.sp,
                    )
                }
            }

            Text(
                "LinkCam keeps streaming with the screen off — stop it from the notification or below. " +
                    "Plug in the phone for long calls. USB: enable USB debugging and pick the phone under “USB (adb)” on the PC.",
                fontSize = 12.sp,
            )
            OutlinedButton(onClick = { stopEverything() }, modifier = Modifier.fillMaxWidth()) { Text("Stop LinkCam") }
            Spacer(Modifier.padding(8.dp))
        }
    }

    @Composable
    private fun ChipRow(label: String, options: List<Pair<String, String>>, selected: String, onSelect: (String) -> Unit) {
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(label, modifier = Modifier.width(92.dp), fontSize = 14.sp)
            options.forEach { (value, text) ->
                FilterChip(selected = value == selected, onClick = { onSelect(value) }, label = { Text(text) })
            }
        }
    }

    @Composable
    private fun SwitchRow(label: String, checked: Boolean, onChange: (Boolean) -> Unit) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
            Text(label, modifier = Modifier.weight(1f))
            Switch(checked = checked, onCheckedChange = onChange)
        }
    }
}
