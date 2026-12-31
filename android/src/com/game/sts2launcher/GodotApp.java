package com.game.sts2launcher;

import org.godotengine.godot.Godot;
import org.godotengine.godot.GodotActivity;
import org.godotengine.godot.GodotLib;

import android.app.ActivityManager;
import android.app.ApplicationExitInfo;
import android.content.Intent;
import android.graphics.Matrix;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.SurfaceView;

import androidx.activity.EdgeToEdge;
import androidx.core.splashscreen.SplashScreen;

import android.content.SharedPreferences;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.security.KeyStore;
import java.util.ArrayList;
import java.util.List;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

import android.content.Context;
import android.net.wifi.WifiManager;
import android.util.Base64;

import org.fmod.FMOD;

// Main activity for the mobile launcher. Handles FMOD initialization, .NET assembly
// setup, PCK loading, LAN multicast, and Android Keystore encryption for credentials.
public class GodotApp extends GodotActivity {
	static {
		// FMOD must load before Godot's GDExtension or FMOD_JNI_GetEnv fails.
		System.loadLibrary("fmod");
		System.loadLibrary("fmodstudio");
		// Required for TLS/SSL (SteamKit2 WebSocket, HTTPS).
		System.loadLibrary("System.Security.Cryptography.Native.Android");
	}

	private static GodotApp instance;
	private WifiManager.MulticastLock multicastLock;
	private String gameDir;
	private Process logcat;
	private int renderScale = 100;
	private static final int MAX_OLD_LOGS = 4;
	private static final String TAG = "STS2Mobile";
	private static final String KEYSTORE_ALIAS = "sts2mobile_credentials";
	private static final String PCK_FILE = "SlayTheSpire2.pck";

	private final Runnable updateWindowAppearance = () -> {
		Godot godot = getGodot();
		if (godot != null) {
			godot.enableImmersiveMode(true, true);
			godot.enableEdgeToEdge(true, true);
			godot.setSystemBarsAppearance();
		}
	};

	@Override
	public void onCreate(Bundle savedInstanceState) {
		instance = this;
		startCrashLog();
		setTempDir();
		// Left behind if Android killed the app during an upload.
		UploadJobService.marker(this).delete();
		UploadJobService.uploaderRunning = true;
		gameDir = new File(getFilesDir(), "game").getAbsolutePath();

		SplashScreen.installSplashScreen(this);
		EdgeToEdge.enable(this);

		// Must be called before any native FMOD calls.
		FMOD.init(this);

		setupAssemblies();
		invalidateTranscodedTextureCache();
		extractAssetFile("FMOD_LOGOS/FMOD Logo White - Transparent Background.png", "fmod_logo.png");

		super.onCreate(savedInstanceState);

		// Android WiFi power saving drops broadcast packets without a MulticastLock.
		try {
			WifiManager wifiMgr = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
			multicastLock = wifiMgr.createMulticastLock("sts2_lan_discovery");
			multicastLock.setReferenceCounted(false);
			multicastLock.acquire();
			Log.i(TAG, "WiFi MulticastLock acquired for LAN discovery");
		} catch (Exception e) {
			Log.w(TAG, "Failed to acquire MulticastLock", e);
		}
	}

	// Harmony writes temporary assemblies to $TMPDIR. Android only sets that for
	// apps on newer versions; without it every game patch fails.
	private void setTempDir() {
		try {
			File tmp = new File(getCacheDir(), "tmp");
			tmp.mkdirs();
			android.system.Os.setenv("TMPDIR", tmp.getAbsolutePath(), true);
		} catch (Exception e) {
			Log.w(TAG, "Failed to set TMPDIR", e);
		}
	}

	// Keeps the last few session logs, plus Android's reason for each recent exit,
	// in Android/data/<package>/files/logs, readable over USB without adb.
	private void startCrashLog() {
		try {
			File dir = getExternalFilesDir("logs");
			if (dir == null) {
				return;
			}
			for (int i = MAX_OLD_LOGS - 1; i >= 0; i--) {
				File from = new File(dir, "session-" + i + ".txt");
				if (from.exists()) {
					from.renameTo(new File(dir, "session-" + (i + 1) + ".txt"));
				}
			}
			logcat = new ProcessBuilder("logcat", "-v", "threadtime", "-b", "main,system,crash",
					"-T", "1", "-f", new File(dir, "session-0.txt").getAbsolutePath(), "-r", "8192", "-n", "1").start();
			ActivityManager am = (ActivityManager) getSystemService(ACTIVITY_SERVICE);
			ActivityManager.MemoryInfo mem = new ActivityManager.MemoryInfo();
			am.getMemoryInfo(mem);
			Log.i(TAG, "Launcher " + BuildConfig.VERSION_NAME + " on " + Build.MANUFACTURER + " " + Build.MODEL
					+ ", Android " + Build.VERSION.RELEASE + ", RAM " + (mem.availMem >> 20) + "/"
					+ (mem.totalMem >> 20) + " MB free, storage " + (getFilesDir().getUsableSpace() >> 20) + " MB free");
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
				for (ApplicationExitInfo e : am.getHistoricalProcessExitReasons(null, 0, 5)) {
					// 1 self, 2 signal, 3 low memory, 4 Java crash, 5 native crash, 6 not responding, 10 user
					Log.i(TAG, "Previous exit: " + new java.util.Date(e.getTimestamp()) + " reason=" + e.getReason()
							+ " status=" + e.getStatus() + " rss=" + (e.getRss() >> 10) + "MB " + e.getDescription());
				}
			}
		} catch (Exception e) {
			Log.w(TAG, "Failed to start session log", e);
		}
	}

	private boolean isNewVersion() {
		SharedPreferences prefs = getSharedPreferences("sts2mobile", MODE_PRIVATE);
		int lastVersion = prefs.getInt("installed_version_code", -1);
		int currentVersion = BuildConfig.VERSION_CODE;
		if (lastVersion == currentVersion) {
			return false;
		}
		Log.i(TAG, "Version changed: " + lastVersion + " -> " + currentVersion);
		return true;
	}

	// Copies .NET BCL from APK assets and game assemblies from the download
	// directory into the location Godot expects. BCL assemblies are re-extracted
	// only when the APK version changes; game assemblies are freshness-checked on
	// EVERY launch, because the in-app depot downloader can update them at any
	// time without an APK change. A skip-if-exists policy here once froze a stale
	// sts2.dll across game updates: new game data (pck) + old game code made card
	// and relic atlas art resolve to wrong regions (scrambled images, correct
	// text) after a game patch that repacked the atlases.
	private void setupAssemblies() {
		File srcDir = findAssembliesDir();
		File destDir = new File(getFilesDir(), ".godot/mono/publish/arm64");

		boolean versionChanged = isNewVersion();

		destDir.mkdirs();

		// Names shipped in the APK's dotnet_bcl assets. These are Android/Mono
		// builds (including our patcher and its dependencies) and must never be
		// overwritten by the depot's desktop CoreCLR variants of the same names.
		java.util.Set<String> bclNames = new java.util.HashSet<>();
		try {
			String[] bclFiles = getAssets().list("dotnet_bcl");
			if (bclFiles != null) {
				for (String name : bclFiles) {
					bclNames.add(name);
				}

				File patcherMarker = new File(destDir, "STS2Mobile.dll");
				if (versionChanged || !patcherMarker.exists()) {
					int count = 0;
					for (String name : bclFiles) {
						copyAsset("dotnet_bcl/" + name, new File(destDir, name));
						count++;
					}
					// Only now: an interrupted copy must be redone on the next launch.
					getSharedPreferences("sts2mobile", MODE_PRIVATE).edit()
							.putInt("installed_version_code", BuildConfig.VERSION_CODE).commit();
					Log.i(TAG, "Copied " + count + " BCL assemblies from assets"
							+ (versionChanged ? " (version change)" : ""));
				}
			}
		} catch (IOException e) {
			Log.e(TAG, "Failed to copy BCL assemblies", e);
		}

		if (!srcDir.exists() || !srcDir.isDirectory()) {
			Log.w(TAG, "Game assemblies source dir not found: " + srcDir.getAbsolutePath());
			return;
		}

		File[] files = srcDir.listFiles();
		if (files == null)
			return;

		int copied = 0;
		int refreshed = 0;
		for (File src : files) {
			if (!src.isFile()) {
				continue;
			}
			String name = src.getName();
			if (name.endsWith(".so")) {
				continue;
			}
			// Protected: the Android build of this assembly comes from the APK.
			if (bclNames.contains(name)) {
				continue;
			}
			File dest = new File(destDir, name);
			boolean stale = dest.exists()
					&& (dest.length() != src.length() || dest.lastModified() < src.lastModified());
			if (dest.exists() && !stale) {
				continue;
			}
			try {
				copyFile(src, dest);
				if (stale) {
					refreshed++;
					Log.i(TAG, "Refreshed updated game assembly: " + name);
				} else {
					copied++;
				}
			} catch (IOException e) {
				Log.e(TAG, "Failed to copy: " + name, e);
			}
		}
		Log.i(TAG, "Game assemblies synced from " + srcDir + " (new=" + copied + ", refreshed=" + refreshed + ")");
	}

	// The custom Godot engine transcodes desktop-only VRAM textures (BPTC/S3TC)
	// to ETC2 on first load and caches them in user://etc2_cache/, keyed by the
	// imported .ctex filename. That filename embeds an md5 of the SOURCE PATH,
	// not the content, so a game update that changes texture content (e.g. the
	// July 2026 atlas repack) silently keeps serving stale transcoded pages —
	// card/relic art then renders from an outdated atlas layout (scrambled
	// images with correct text). Wipe the cache whenever the game pck changes,
	// tracked via a size+mtime stamp file inside the cache dir.
	private void invalidateTranscodedTextureCache() {
		try {
			File pck = new File(gameDir, PCK_FILE);
			if (!pck.exists()) {
				return;
			}
			String stampValue = pck.length() + ":" + pck.lastModified();
			File cacheDir = new File(getFilesDir(), "etc2_cache");
			File stampFile = new File(cacheDir, ".pck_stamp");

			String existing = null;
			if (stampFile.exists()) {
				try (java.io.BufferedReader r = new java.io.BufferedReader(new java.io.FileReader(stampFile))) {
					existing = r.readLine();
				} catch (IOException ignored) {
				}
			}
			if (stampValue.equals(existing)) {
				return;
			}

			if (cacheDir.exists()) {
				int deleted = deleteRecursively(cacheDir);
				Log.i(TAG, "Game pck changed; cleared " + deleted + " stale transcoded texture cache entries");
			}
			cacheDir.mkdirs();
			try (OutputStream out = new FileOutputStream(stampFile)) {
				out.write(stampValue.getBytes());
			}
		} catch (Exception e) {
			Log.w(TAG, "Failed to invalidate transcoded texture cache", e);
		}
	}

	private int deleteRecursively(File f) {
		int count = 0;
		File[] children = f.listFiles();
		if (children != null) {
			for (File c : children) {
				count += deleteRecursively(c);
			}
		}
		if (f.delete()) {
			count++;
		}
		return count;
	}

	private File findAssembliesDir() {
		File gameDirFile = new File(gameDir);
		if (gameDirFile.exists() && gameDirFile.isDirectory()) {
			File[] children = gameDirFile.listFiles();
			if (children != null) {
				for (File child : children) {
					if (child.isDirectory() && child.getName().startsWith("data_")) {
						Log.i(TAG, "Found assemblies dir: " + child.getName());
						return child;
					}
				}
			}
		}
		return new File(gameDir, "data_sts2_windows_x86_64");
	}

	// Copies through a temp file so an interrupted copy never looks complete.
	private void copyAsset(String assetPath, File dest) throws IOException {
		File partial = new File(dest.getPath() + ".partial");
		try (InputStream in = getAssets().open(assetPath);
				OutputStream out = new FileOutputStream(partial)) {
			byte[] buf = new byte[65536];
			int len;
			while ((len = in.read(buf)) > 0) {
				out.write(buf, 0, len);
			}
		}
		if (!partial.renameTo(dest)) {
			throw new IOException("Could not move " + partial + " into place");
		}
	}

	private void copyFile(File src, File dest) throws IOException {
		try (InputStream in = new FileInputStream(src);
				OutputStream out = new FileOutputStream(dest)) {
			byte[] buf = new byte[8192];
			int len;
			while ((len = in.read(buf)) > 0) {
				out.write(buf, 0, len);
			}
		}
	}

	// Extracts a single file from APK assets to the files directory.
	private void extractAssetFile(String assetPath, String destName) {
		File dest = new File(getFilesDir(), destName);
		if (dest.exists())
			return;
		try (InputStream in = getAssets().open(assetPath);
				OutputStream out = new FileOutputStream(dest)) {
			byte[] buf = new byte[4096];
			int len;
			while ((len = in.read(buf)) > 0) {
				out.write(buf, 0, len);
			}
		} catch (IOException e) {
			Log.w(TAG, "Failed to extract " + assetPath, e);
		}
	}

	@Override
	public List<String> getCommandLine() {
		List<String> commands = new ArrayList<>(super.getCommandLine());
		File pckFile = new File(gameDir, PCK_FILE);
		if (pckFile.exists()) {
			commands.add("--main-pack");
			commands.add(pckFile.getAbsolutePath());
			Log.i(TAG, "Loading PCK from: " + pckFile.getAbsolutePath());
		} else {
			// No game files yet; use bootstrap PCK so Godot can initialize for the
			// launcher.
			String bootstrapPck = extractBootstrapPck();
			if (bootstrapPck != null) {
				commands.add("--main-pack");
				commands.add(bootstrapPck);
				Log.i(TAG, "Using bootstrap PCK for launcher-only mode");
			}
		}
		return commands;
	}

	private String extractBootstrapPck() {
		File dest = new File(getFilesDir(), "bootstrap.pck");
		if (dest.exists()) {
			return dest.getAbsolutePath();
		}
		try {
			copyAsset("bootstrap.pck", dest);
			return dest.getAbsolutePath();
		} catch (IOException e) {
			Log.e(TAG, "Failed to extract bootstrap PCK", e);
			return null;
		}
	}

	@Override
	public void onResume() {
		super.onResume();
		updateWindowAppearance.run();
	}

	@Override
	public void onGodotMainLoopStarted() {
		super.onGodotMainLoopStarted();
		runOnUiThread(updateWindowAppearance);
		runOnUiThread(this::startRenderScale);
	}

	// Renders at a lower resolution than the screen's. The display hardware does
	// the stretching, so it costs nothing.
	private void startRenderScale() {
		renderScale = getSharedPreferences("sts2mobile", MODE_PRIVATE).getInt("render_scale", 100);
		SurfaceView view = getGodot().getRenderView().getView();
		// The size changes when a foldable is opened or closed.
		view.addOnLayoutChangeListener((v, l, t, r, b, oldL, oldT, oldR, oldB) -> {
			if (r - l != oldR - oldL || b - t != oldB - oldT) {
				v.post(this::applyRenderScale);
			}
		});
		if (renderScale != 100) {
			applyRenderScale();
		}
	}

	private void applyRenderScale() {
		SurfaceView view = getGodot().getRenderView().getView();
		if (renderScale == 100) {
			view.getHolder().setSizeFromLayout();
		} else {
			view.getHolder().setFixedSize(view.getWidth() * renderScale / 100, view.getHeight() * renderScale / 100);
		}
	}

	public int getRenderScale() {
		return renderScale;
	}

	public void setRenderScale(int percent) {
		getSharedPreferences("sts2mobile", MODE_PRIVATE).edit().putInt("render_scale", percent).apply();
		runOnUiThread(() -> {
			renderScale = percent;
			applyRenderScale();
		});
	}

	// The game expects positions in the pixels it renders, not those of the screen.
	private MotionEvent toRenderPixels(MotionEvent event) {
		MotionEvent scaled = MotionEvent.obtain(event);
		Matrix matrix = new Matrix();
		matrix.setScale(renderScale / 100f, renderScale / 100f);
		scaled.transform(matrix);
		return scaled;
	}

	@Override
	public boolean dispatchTouchEvent(MotionEvent event) {
		if (renderScale == 100) {
			return super.dispatchTouchEvent(event);
		}
		MotionEvent scaled = toRenderPixels(event);
		boolean handled = super.dispatchTouchEvent(scaled);
		scaled.recycle();
		return handled;
	}

	@Override
	public boolean dispatchGenericMotionEvent(MotionEvent event) {
		if (renderScale == 100 || !event.isFromSource(InputDevice.SOURCE_CLASS_POINTER)) {
			return super.dispatchGenericMotionEvent(event);
		}
		MotionEvent scaled = toRenderPixels(event);
		boolean handled = super.dispatchGenericMotionEvent(scaled);
		scaled.recycle();
		return handled;
	}

	@Override
	protected void onStop() {
		UploadJobService.scheduleIfUploading(this);
		super.onStop();
	}

	@Override
	protected void onDestroy() {
		if (multicastLock != null && multicastLock.isHeld()) {
			multicastLock.release();
			Log.i(TAG, "WiFi MulticastLock released");
		}
		FMOD.close();
		super.onDestroy();
	}

	public static GodotApp getInstance() {
		return instance;
	}

	public String getGameDir() {
		return gameDir;
	}

	public String getVersionName() {
		return BuildConfig.VERSION_NAME;
	}

	// Called from the game thread.
	public void restartApp() {
		Log.i(TAG, "Restarting app...");
		// Our engine writes compiled shaders to disk when it loses focus. The exit
		// below would come first and lose them, including a whole shader warmup.
		GodotLib.focusout();
		if (logcat != null) {
			logcat.destroy();
		}
		Intent intent = getPackageManager().getLaunchIntentForPackage(getPackageName());
		if (intent != null) {
			intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
			startActivity(intent);
		}
		Runtime.getRuntime().exit(0);
	}

	// AES-256-GCM encryption via Android Keystore (hardware-backed TEE).
	private SecretKey getOrCreateKeystoreKey() throws Exception {
		KeyStore keyStore = KeyStore.getInstance("AndroidKeyStore");
		keyStore.load(null);

		if (keyStore.containsAlias(KEYSTORE_ALIAS)) {
			return ((KeyStore.SecretKeyEntry) keyStore.getEntry(KEYSTORE_ALIAS, null)).getSecretKey();
		}

		KeyGenerator keyGen = KeyGenerator.getInstance(
				android.security.keystore.KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
		keyGen.init(new android.security.keystore.KeyGenParameterSpec.Builder(
				KEYSTORE_ALIAS,
				android.security.keystore.KeyProperties.PURPOSE_ENCRYPT
						| android.security.keystore.KeyProperties.PURPOSE_DECRYPT)
				.setBlockModes(android.security.keystore.KeyProperties.BLOCK_MODE_GCM)
				.setEncryptionPaddings(android.security.keystore.KeyProperties.ENCRYPTION_PADDING_NONE)
				.setKeySize(256)
				.build());
		return keyGen.generateKey();
	}

	public String encryptString(String plaintext) {
		try {
			SecretKey key = getOrCreateKeystoreKey();
			Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
			cipher.init(Cipher.ENCRYPT_MODE, key);
			byte[] iv = cipher.getIV();
			byte[] ciphertext = cipher.doFinal(plaintext.getBytes("UTF-8"));

			// Format: [iv_length (1 byte)] [iv] [ciphertext]
			byte[] result = new byte[1 + iv.length + ciphertext.length];
			result[0] = (byte) iv.length;
			System.arraycopy(iv, 0, result, 1, iv.length);
			System.arraycopy(ciphertext, 0, result, 1 + iv.length, ciphertext.length);
			return Base64.encodeToString(result, Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "Encryption failed", e);
			return null;
		}
	}

	public String decryptString(String encrypted) {
		try {
			byte[] blob = Base64.decode(encrypted, Base64.NO_WRAP);
			int ivLength = blob[0] & 0xFF;
			byte[] iv = new byte[ivLength];
			System.arraycopy(blob, 1, iv, 0, ivLength);
			byte[] ciphertext = new byte[blob.length - 1 - ivLength];
			System.arraycopy(blob, 1 + ivLength, ciphertext, 0, ciphertext.length);

			SecretKey key = getOrCreateKeystoreKey();
			Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
			cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, iv));
			byte[] plaintext = cipher.doFinal(ciphertext);
			return new String(plaintext, "UTF-8");
		} catch (Exception e) {
			Log.e(TAG, "Decryption failed", e);
			return null;
		}
	}

	// Returns true if the app has permission to write to shared external storage.
	public boolean hasStoragePermission() {
		if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
			return android.os.Environment.isExternalStorageManager();
		}
		return checkSelfPermission(
				android.Manifest.permission.WRITE_EXTERNAL_STORAGE) == android.content.pm.PackageManager.PERMISSION_GRANTED;
	}

	// Requests external storage permission. On Android 11+, opens the system
	// settings
	// page for "All files access". On older versions, shows the runtime permission
	// dialog.
	public void requestStoragePermission() {
		if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
			try {
				Intent intent = new Intent(android.provider.Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION);
				intent.setData(android.net.Uri.parse("package:" + getPackageName()));
				startActivity(intent);
			} catch (Exception e) {
				Log.w(TAG, "Failed to open app-specific storage settings, trying general", e);
				Intent intent = new Intent(android.provider.Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION);
				startActivity(intent);
			}
		} else {
			requestPermissions(new String[] { android.Manifest.permission.WRITE_EXTERNAL_STORAGE }, 1);
		}
	}

	public void deleteKeystoreKey() {
		try {
			KeyStore keyStore = KeyStore.getInstance("AndroidKeyStore");
			keyStore.load(null);
			keyStore.deleteEntry(KEYSTORE_ALIAS);
		} catch (Exception e) {
			Log.e(TAG, "Failed to delete keystore key", e);
		}
	}
}
