package com.linkcam

import android.content.Context
import android.util.Base64
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONArray
import org.json.JSONObject

data class PairedPc(val id: String, val name: String, val key: ByteArray, val added: Long)

/**
 * Trusted PCs, stored in the app's private storage. A PC becomes trusted when the user scans the
 * QR code the Windows app shows: {"app":"linkcam","v":1,"id":"…","name":"…","key":"<base64 32 bytes>"}.
 */
class PairingStore private constructor(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("linkcam_pairing", Context.MODE_PRIVATE)
    private val _pcs = MutableStateFlow(load())
    val pcs: StateFlow<List<PairedPc>> = _pcs

    @Synchronized
    fun find(id: String): PairedPc? = _pcs.value.firstOrNull { it.id == id }

    /** Returns the paired PC, or an error message for the user. */
    @Synchronized
    fun addFromQr(text: String): Result<PairedPc> {
        val obj = try {
            JSONObject(text)
        } catch (e: Exception) {
            return Result.failure(IllegalArgumentException("That QR code isn't from the LinkCam Windows app."))
        }
        if (obj.optString("app") != "linkcam") {
            return Result.failure(IllegalArgumentException("That QR code isn't from the LinkCam Windows app."))
        }
        val id = obj.optString("id")
        val key = try {
            Base64.decode(obj.optString("key"), Base64.DEFAULT)
        } catch (e: Exception) {
            ByteArray(0)
        }
        if (id.isEmpty() || key.size != 32) {
            return Result.failure(IllegalArgumentException("The QR code is damaged or from an incompatible version."))
        }
        val pc = PairedPc(id, obj.optString("name", "PC"), key, System.currentTimeMillis())
        save(_pcs.value.filter { it.id != id } + pc)
        return Result.success(pc)
    }

    @Synchronized
    fun remove(id: String) = save(_pcs.value.filter { it.id != id })

    private fun save(list: List<PairedPc>) {
        val arr = JSONArray()
        for (pc in list) {
            arr.put(
                JSONObject()
                    .put("id", pc.id)
                    .put("name", pc.name)
                    .put("key", Base64.encodeToString(pc.key, Base64.NO_WRAP))
                    .put("added", pc.added)
            )
        }
        prefs.edit().putString("pcs", arr.toString()).apply()
        _pcs.value = list
    }

    private fun load(): List<PairedPc> {
        val raw = prefs.getString("pcs", null) ?: return emptyList()
        return try {
            val arr = JSONArray(raw)
            (0 until arr.length()).map { i ->
                val o = arr.getJSONObject(i)
                PairedPc(o.getString("id"), o.optString("name", "PC"), Base64.decode(o.getString("key"), Base64.DEFAULT), o.optLong("added"))
            }
        } catch (e: Exception) {
            emptyList()
        }
    }

    companion object {
        @Volatile
        private var instance: PairingStore? = null

        fun get(context: Context): PairingStore =
            instance ?: synchronized(this) { instance ?: PairingStore(context).also { instance = it } }
    }
}
