package com.game.sts2launcher;

import android.app.job.JobInfo;
import android.app.job.JobParameters;
import android.app.job.JobScheduler;
import android.app.job.JobService;
import android.content.ComponentName;
import android.content.Context;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;

import java.io.File;

// Lets save uploads finish after the player leaves the app. Android 15 cuts a
// background app's network after 5 seconds and freezes the app soon after; it
// does neither while this job runs. The uploads
// themselves happen in C# (CloudUploadQueue), which keeps a marker file for as
// long as there is something to send.
public class UploadJobService extends JobService {
	private static final String TAG = "STS2Mobile";
	private static final int JOB_ID = 1;
	private static final long POLL_MS = 500;
	private static final long MAX_MS = 60_000;

	// Set by GodotApp. False in a process Android started only for this job.
	static volatile boolean uploaderRunning;

	private final Handler handler = new Handler(Looper.getMainLooper());
	private Runnable poll;

	static File marker(Context context) {
		return new File(context.getFilesDir(), "cloud_uploading");
	}

	// Call when the app leaves the screen.
	static void scheduleIfUploading(Context context) {
		if (!marker(context).exists()) {
			return;
		}
		try {
			JobInfo.Builder job = new JobInfo.Builder(JOB_ID, new ComponentName(context, UploadJobService.class))
					.setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY);
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
				job.setExpedited(true);
			}
			JobScheduler scheduler = (JobScheduler) context.getSystemService(JOB_SCHEDULER_SERVICE);
			int result = scheduler.schedule(job.build());
			if (result != JobScheduler.RESULT_SUCCESS && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
				// Out of expedited quota: an ordinary job may still run soon enough.
				result = scheduler.schedule(job.setExpedited(false).build());
			}
			Log.i(TAG, "Uploads continue in the background, job scheduled=" + (result == JobScheduler.RESULT_SUCCESS));
		} catch (Exception e) {
			Log.w(TAG, "Could not schedule the upload job", e);
		}
	}

	@Override
	public boolean onStartJob(JobParameters params) {
		// A new process has no uploader; the launcher resumes the uploads next time.
		if (!uploaderRunning || !marker(this).exists()) {
			return false;
		}
		Log.i(TAG, "Upload job started");
		long deadline = SystemClock.elapsedRealtime() + MAX_MS;
		poll = () -> {
			boolean uploading = marker(this).exists();
			if (uploading && SystemClock.elapsedRealtime() < deadline) {
				handler.postDelayed(poll, POLL_MS);
				return;
			}
			Log.i(TAG, uploading ? "Upload job continues later" : "Upload job done");
			jobFinished(params, uploading);
		};
		handler.post(poll);
		return true;
	}

	@Override
	public boolean onStopJob(JobParameters params) {
		// For example because the network is gone: run again when it is back.
		handler.removeCallbacks(poll);
		return marker(this).exists();
	}
}
