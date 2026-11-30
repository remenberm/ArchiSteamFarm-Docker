// ----------------------------------------------------------------------------------------------
//     _                _      _  ____   _                           _____
//    / \    _ __  ___ | |__  (_)/ ___| | |_  ___   __ _  _ __ ___  |  ___|__ _  _ __  _ __ ___
//   / _ \  | '__|/ __|| '_ \ | |\___ \ | __|/ _ \ / _` || '_ ` _ \ | |_  / _` || '__|| '_ ` _ \
//  / ___ \ | |  | (__ | | | || | ___) || |_|  __/| (_| || | | | ||  _|| (_| || |   | | | | | |
// /_/   \_\|_|   \___||_| |_||_||____/  \__|\___| \__,_||_| |_| |_||_|   \__,_||_|   |_| |_| |_|
// ----------------------------------------------------------------------------------------------
// |
// Copyright 2015-2026 Łukasz "JustArchi" Domeradzki
// Contact: JustArchi@JustArchi.net
// |
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// |
// http://www.apache.org/licenses/LICENSE-2.0
// |
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ArchiSteamFarm.Core;

namespace ArchiSteamFarm.Storage;

/// <summary>
///     Two-way synchronisation of the <c>config</c> directory with an S3 (or S3-compatible) bucket, allowing ASF to run
///     on fully ephemeral storage, such as stateless containers without any persistent volume.
///     Configuration knobs are documented in <c>S3-STORAGE.md</c>.
/// </summary>
internal static class S3ConfigStorage {
	internal const string AccessKeyVariable = "ASF_S3_ACCESS_KEY";
	internal const string BucketVariable = "ASF_S3_BUCKET";
	internal const string EndpointVariable = "ASF_S3_ENDPOINT";
	internal const string ForcePathStyleVariable = "ASF_S3_FORCE_PATH_STYLE";
	internal const string KMSKeyIDVariable = "ASF_S3_SSE_KMS_KEY_ID";
	internal const string MirrorDeletesVariable = "ASF_S3_MIRROR_DELETES";
	internal const string PrefixVariable = "ASF_S3_PREFIX";
	internal const string ReadOnlyVariable = "ASF_S3_READ_ONLY";
	internal const string RegionVariable = "ASF_S3_REGION";
	internal const string SecretKeyVariable = "ASF_S3_SECRET_KEY";
	internal const string SessionTokenVariable = "ASF_S3_SESSION_TOKEN";
	internal const string SSEVariable = "ASF_S3_SSE";
	internal const string StorageClassVariable = "ASF_S3_STORAGE_CLASS";
	internal const string SyncIntervalVariable = "ASF_S3_SYNC_INTERVAL";

	private const string LogPrefix = "[S3 Config] ";
	private const long MetadataToleranceTicks = TimeSpan.TicksPerSecond * 2;
	private const int QueueDelay = 3000;
	private const int TransferConcurrency = 4;

	internal static bool IsEnabled => CurrentOptions != null;

	private static readonly ConcurrentDictionary<string, byte> DirtyFiles = new(StringComparer.Ordinal);
	private static readonly ConcurrentDictionary<string, byte> EnvironmentManagedFiles = new(StringComparer.Ordinal);
	private static readonly Dictionary<string, FileState> SyncedFiles = new(StringComparer.Ordinal);
	private static readonly SemaphoreSlim SyncSemaphore = new(1, 1);

	private static CancellationTokenSource? BackgroundCancellationTokenSource;
	private static Task? BackgroundTask;
	private static AmazonS3Client? Client;
	private static string ConfigDirectory = SharedInfo.ConfigDirectory;
	private static Options? CurrentOptions;
	private static FileSystemWatcher? Watcher;

	/// <summary>
	///     Pulls the configuration from the bucket and starts watching the local config directory for changes.
	///     Returns <see langword="false" /> only when the storage has been explicitly requested and can't be initialized.
	/// </summary>
	internal static async Task<bool> InitializeAsync(string configDirectory, IEnumerable<string> environmentManagedFiles, CancellationToken cancellationToken = default) {
		ArgumentException.ThrowIfNullOrEmpty(configDirectory);
		ArgumentNullException.ThrowIfNull(environmentManagedFiles);

		Options? options = ParseOptions();

		if (options == null) {
			return true;
		}

		CurrentOptions = options;
		ConfigDirectory = configDirectory;

		foreach (string filePath in environmentManagedFiles) {
			string? relativePath = TryGetRelativePath(filePath);

			if (relativePath != null) {
				EnvironmentManagedFiles[relativePath] = 0;
			}
		}

		try {
			Directory.CreateDirectory(configDirectory);
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericException(e);

			return false;
		}

		Client = CreateClient(options);

		if (Client == null) {
			return false;
		}

		ASF.ArchiLogger.LogGenericInfo($"{LogPrefix}Using bucket '{options.Bucket}' with prefix '{options.Prefix}', region '{options.Region}'");

		if (!await SyncAsync(true, false, cancellationToken).ConfigureAwait(false)) {
			return false;
		}

		StartBackground();

		return true;
	}

	/// <summary>
	///     Pushes all pending changes to the bucket and disposes of the underlying resources. Meant to be called once,
	///     as a part of the shutdown sequence.
	/// </summary>
	internal static async Task FlushAsync() {
		if (CurrentOptions == null) {
			return;
		}

		if (BackgroundCancellationTokenSource != null) {
			await BackgroundCancellationTokenSource.CancelAsync().ConfigureAwait(false);

			BackgroundCancellationTokenSource.Dispose();
			BackgroundCancellationTokenSource = null;
		}

		if (BackgroundTask != null) {
			try {
				await BackgroundTask.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericDebuggingException(e);
			}

			BackgroundTask = null;
		}

		Watcher?.Dispose();
		Watcher = null;

		using CancellationTokenSource flushCancellationTokenSource = new(TimeSpan.FromSeconds(45));

		try {
			await PushLocalChangesAsync(flushCancellationTokenSource.Token).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			ASF.ArchiLogger.LogGenericWarning($"{LogPrefix}Final synchronisation timed out, some changes may not have been saved");
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericException(e);
		}

		Client?.Dispose();
		Client = null;
		CurrentOptions = null;
	}

	private static AmazonS3Client? CreateClient(Options options) {
		try {
			AmazonS3Config config = new() {
				ForcePathStyle = options.ForcePathStyle,
				MaxErrorRetry = 3,
				RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(options.Region),
				Timeout = TimeSpan.FromSeconds(120)
			};

			if (!string.IsNullOrEmpty(options.Endpoint)) {
				config.ServiceURL = options.Endpoint;
			}

			if (!string.IsNullOrEmpty(options.AccessKey)) {
				AWSCredentials credentials = string.IsNullOrEmpty(options.SessionToken) ? new BasicAWSCredentials(options.AccessKey, options.SecretKey) : new SessionAWSCredentials(options.AccessKey, options.SecretKey, options.SessionToken);

				return new AmazonS3Client(credentials, config);
			}

			return new AmazonS3Client(config);
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericException(e);

			return null;
		}
	}

	private static async Task DownloadAsync(string relativePath, RemoteFile remote, CancellationToken cancellationToken) {
		if (Client == null) {
			return;
		}

		string localPath = GetLocalPath(relativePath);
		string? directory = Path.GetDirectoryName(localPath);

		if (!string.IsNullOrEmpty(directory)) {
			Directory.CreateDirectory(directory);
		}

		string temporaryPath = localPath + ".s3tmp";

		try {
			using GetObjectResponse response = await Client.GetObjectAsync(new GetObjectRequest { BucketName = CurrentOptions!.Bucket, Key = GetRemoteKey(relativePath) }, cancellationToken).ConfigureAwait(false);

			FileStream fileStream = new(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);

			await using (fileStream.ConfigureAwait(false)) {
				await response.ResponseStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
			}

			File.Move(temporaryPath, localPath, true);

			try {
				File.SetLastWriteTimeUtc(localPath, remote.LastModifiedUtc);
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericDebuggingException(e);
			}

			FileInfo fileInfo = new(localPath);
			RecordSynced(relativePath, fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length, remote.ETag);

			ASF.ArchiLogger.LogGenericInfo($"{LogPrefix}Downloaded {relativePath}");
		} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		} catch (Exception e) {
			TryDelete(temporaryPath);

			ASF.ArchiLogger.LogGenericWarningException(e);
		}
	}

	private static async Task<Dictionary<string, RemoteFile>> ListRemoteAsync(CancellationToken cancellationToken) {
		Dictionary<string, RemoteFile> result = new(StringComparer.Ordinal);

		if (Client == null) {
			return result;
		}

		string? continuationToken = null;

		do {
			ListObjectsV2Request request = new() {
				BucketName = CurrentOptions!.Bucket,
				ContinuationToken = continuationToken,
				Prefix = string.IsNullOrEmpty(CurrentOptions.Prefix) ? null : CurrentOptions.Prefix + "/"
			};

			ListObjectsV2Response response = await Client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);

			foreach (S3Object s3Object in response.S3Objects) {
				if (string.IsNullOrEmpty(s3Object.Key) || s3Object.Key.EndsWith('/', StringComparison.Ordinal)) {
					continue;
				}

				string key = s3Object.Key;

				if (!string.IsNullOrEmpty(CurrentOptions.Prefix)) {
					if (!key.StartsWith(CurrentOptions.Prefix + "/", StringComparison.Ordinal)) {
						continue;
					}

					key = key[(CurrentOptions.Prefix.Length + 1)..];
				}

				if (string.IsNullOrEmpty(key) || !IsSafeRelativePath(key)) {
					continue;
				}

				result[key] = new RemoteFile(s3Object.LastModified.ToUniversalTime(), s3Object.ETag, s3Object.Size);
			}

			continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
		} while (!string.IsNullOrEmpty(continuationToken));

		return result;
	}

	private static void OnChanged(object sender, FileSystemEventArgs e) {
		if (e.ChangeType == WatcherChangeTypes.Deleted || string.IsNullOrEmpty(e.FullPath)) {
			return;
		}

		string? relativePath = TryGetRelativePath(e.FullPath);

		if (relativePath == null || EnvironmentManagedFiles.ContainsKey(relativePath) || ShouldIgnore(relativePath)) {
			return;
		}

		DirtyFiles[relativePath] = 0;
	}

	private static void OnRenamed(object sender, RenamedEventArgs e) {
		if (!string.IsNullOrEmpty(e.FullPath)) {
			OnChanged(sender, e);
		}
	}

	private static Options? ParseOptions() {
		string? bucket = Environment.GetEnvironmentVariable(BucketVariable);

		if (string.IsNullOrWhiteSpace(bucket)) {
			return null;
		}

		string prefix = (Environment.GetEnvironmentVariable(PrefixVariable) ?? string.Empty).Trim().Trim('/');
		string? accessKey = Environment.GetEnvironmentVariable(AccessKeyVariable);
		string? secretKey = Environment.GetEnvironmentVariable(SecretKeyVariable);

		if (!string.IsNullOrEmpty(accessKey) && string.IsNullOrEmpty(secretKey)) {
			ASF.ArchiLogger.LogGenericError($"{AccessKeyVariable} is set without {SecretKeyVariable}");

			return null;
		}

		string? regionValue = Environment.GetEnvironmentVariable(RegionVariable);
		string region = string.IsNullOrWhiteSpace(regionValue) ? "us-east-1" : regionValue!;

		string? endpoint = Environment.GetEnvironmentVariable(EndpointVariable);

		if (!string.IsNullOrWhiteSpace(endpoint) && !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? _)) {
			ASF.ArchiLogger.LogGenericError($"{EndpointVariable} is not a valid URL: {endpoint}");

			return null;
		}

		Options options = new(
			bucket.Trim(),
			prefix,
			endpoint?.Trim(),
			region,
			accessKey,
			secretKey,
			Environment.GetEnvironmentVariable(SessionTokenVariable),
			ParseBoolean(ForcePathStyleVariable, !string.IsNullOrWhiteSpace(endpoint)),
			ParseBoolean(ReadOnlyVariable, false),
			ParseBoolean(MirrorDeletesVariable, false),
			Environment.GetEnvironmentVariable(SSEVariable),
			Environment.GetEnvironmentVariable(KMSKeyIDVariable),
			Environment.GetEnvironmentVariable(StorageClassVariable),
			ParseTimeSpan()
		);

		return options;

		static TimeSpan ParseTimeSpan() {
			string? value = Environment.GetEnvironmentVariable(SyncIntervalVariable);

			if (string.IsNullOrWhiteSpace(value) || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds < 5) {
				return TimeSpan.FromSeconds(60);
			}

			return TimeSpan.FromSeconds(seconds);
		}
	}

	private static bool ParseBoolean(string variable, bool defaultValue) {
		ArgumentException.ThrowIfNullOrEmpty(variable);

		string? value = Environment.GetEnvironmentVariable(variable);

		if (string.IsNullOrEmpty(value)) {
			return defaultValue;
		}

		switch (value.ToUpperInvariant()) {
			case "1" or "TRUE" or "YES" or "ON":
				return true;
			case "0" or "FALSE" or "NO" or "OFF":
				return false;
			default:
				ASF.ArchiLogger.LogGenericWarning($"{variable} has invalid boolean value: {value}, using default of {defaultValue}");

				return defaultValue;
		}
	}

	private static async Task PushDirtyAsync(CancellationToken cancellationToken) {
		if (DirtyFiles.IsEmpty) {
			return;
		}

		List<string> pending = [];

		foreach (string relativePath in DirtyFiles.Keys) {
			if (DirtyFiles.TryRemove(relativePath, out _)) {
				pending.Add(relativePath);
			}
		}

		await PushFilesAsync(pending, cancellationToken).ConfigureAwait(false);
	}

	private static async Task PushLocalChangesAsync(CancellationToken cancellationToken) {
		if (CurrentOptions == null || CurrentOptions.ReadOnly) {
			return;
		}

		await PushDirtyAsync(cancellationToken).ConfigureAwait(false);

		List<string> changedFiles = [];

		foreach ((string relativePath, LocalFile localFile) in EnumerateLocalFiles()) {
			if (TryGetSynced(relativePath, out FileState state) && (state.Ticks == localFile.Ticks) && (state.Length == localFile.Length)) {
				continue;
			}

			changedFiles.Add(relativePath);
		}

		await PushFilesAsync(changedFiles, cancellationToken).ConfigureAwait(false);
	}

	private static async Task PushFilesAsync(List<string> relativePaths, CancellationToken cancellationToken) {
		if (relativePaths.Count == 0 || CurrentOptions == null || CurrentOptions.ReadOnly) {
			return;
		}

		await Parallel.ForEachAsync(relativePaths, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = TransferConcurrency }, async (relativePath, token) => await UploadAsync(relativePath, token).ConfigureAwait(false)).ConfigureAwait(false);
	}

	private static void RecordSynced(string relativePath, long ticks, long length, string? eTag) {
		lock (SyncedFiles) {
			SyncedFiles[relativePath] = new FileState(ticks, length, eTag);
		}
	}

	private static bool TryGetSynced(string relativePath, out FileState state) {
		lock (SyncedFiles) {
			return SyncedFiles.TryGetValue(relativePath, out state);
		}
	}

	private static async Task<bool> SyncAsync(bool bootstrap, bool pushOnly, CancellationToken cancellationToken) {
		if (CurrentOptions == null || Client == null) {
			return true;
		}

		await SyncSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

		try {
			Dictionary<string, RemoteFile> remoteFiles;

			try {
				remoteFiles = await ListRemoteAsync(cancellationToken).ConfigureAwait(false);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw;
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericWarningException(e);

				if (bootstrap) {
					ASF.ArchiLogger.LogGenericError($"{LogPrefix}Unable to read the configuration from the bucket");

					return false;
				}

				return true;
			}

			Dictionary<string, LocalFile> localFiles = EnumerateLocalFiles();

			HashSet<string> allPaths = new(remoteFiles.Keys, StringComparer.Ordinal);

			allPaths.UnionWith(localFiles.Keys);

			List<string> toUpload = [];

			foreach (string relativePath in allPaths) {
				if (EnvironmentManagedFiles.ContainsKey(relativePath) || ShouldIgnore(relativePath)) {
					continue;
				}

				RemoteFile? remoteFile = remoteFiles.GetValueOrDefault(relativePath);
				LocalFile? localFile = localFiles.GetValueOrDefault(relativePath);

				if ((localFile != null) && (remoteFile != null)) {
					if (TryGetSynced(relativePath, out FileState state) && (state.Length == localFile.Length) && (state.Ticks == localFile.Ticks)) {
						// The file has not changed locally since the last successful transfer, only the bucket object can be newer
						if (!string.Equals(state.ETag, remoteFile.ETag, StringComparison.Ordinal)) {
							await DownloadAsync(relativePath, remoteFile, cancellationToken).ConfigureAwait(false);
						}

						continue;
					}

					ASF.ArchiLogger.LogGenericDebug(LogPrefix + "Reconcile " + relativePath + ": local=" + localFile.Ticks.ToString(CultureInfo.InvariantCulture) + " remote=" + remoteFile.LastModifiedUtc.Ticks.ToString(CultureInfo.InvariantCulture) + " delta=" + (localFile.Ticks - remoteFile.LastModifiedUtc.Ticks).ToString(CultureInfo.InvariantCulture));

					if (localFile.Ticks > remoteFile.LastModifiedUtc.Ticks + MetadataToleranceTicks) {
						toUpload.Add(relativePath);
					} else if (remoteFile.LastModifiedUtc.Ticks > localFile.Ticks + MetadataToleranceTicks) {
						await DownloadAsync(relativePath, remoteFile, cancellationToken).ConfigureAwait(false);
					} else {
						RecordSynced(relativePath, localFile.Ticks, localFile.Length, remoteFile.ETag);
					}

					continue;
				}

				if (remoteFile != null) {
					if (pushOnly) {
						continue;
					}

					if (TryGetSynced(relativePath, out _)) {
						// We have seen this file before, so its absence is either a local deletion or a transient gap
						// caused by an atomic write. Only mirror the deletion when explicitly asked to.
						if (CurrentOptions.MirrorDeletes) {
							await DeleteAsync(relativePath, cancellationToken).ConfigureAwait(false);
						}

						continue;
					}

					await DownloadAsync(relativePath, remoteFile, cancellationToken).ConfigureAwait(false);

					continue;
				}

				if ((localFile != null) && (localFile.Length > 0)) {
					toUpload.Add(relativePath);
				}
			}

			await PushFilesAsync(toUpload, cancellationToken).ConfigureAwait(false);

			if (bootstrap) {
				ASF.ArchiLogger.LogGenericInfo($"{LogPrefix}Synchronised {allPaths.Count} configuration entries with the bucket");
			}

			return true;
		} finally {
			SyncSemaphore.Release();
		}
	}

	private static void StartBackground() {
		BackgroundCancellationTokenSource = new CancellationTokenSource();

		try {
			Watcher = new FileSystemWatcher(ConfigDirectory) {
				IncludeSubdirectories = true,
				InternalBufferSize = 64 * 1024,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
			};

			Watcher.Changed += OnChanged;
			Watcher.Created += OnChanged;
			Watcher.Renamed += OnRenamed;
			Watcher.EnableRaisingEvents = true;
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericWarningException(e);
			ASF.ArchiLogger.LogGenericWarning($"{LogPrefix}Filesystem watching is unavailable, falling back to periodic synchronisation only");
		}

		BackgroundTask = RunBackgroundAsync(BackgroundCancellationTokenSource.Token);
	}

	private static async Task RunBackgroundAsync(CancellationToken cancellationToken) {
		DateTime nextFullSync = DateTime.UtcNow + CurrentOptions!.SyncInterval;

		while (!cancellationToken.IsCancellationRequested) {
			try {
				await Task.Delay(QueueDelay, cancellationToken).ConfigureAwait(false);
			} catch (OperationCanceledException) {
				return;
			}

			try {
				await PushDirtyAsync(cancellationToken).ConfigureAwait(false);

				if (DateTime.UtcNow >= nextFullSync) {
					await SyncAsync(false, false, cancellationToken).ConfigureAwait(false);

					nextFullSync = DateTime.UtcNow + CurrentOptions.SyncInterval;
				}
			} catch (OperationCanceledException) {
				return;
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericWarningException(e);

				nextFullSync = DateTime.UtcNow + CurrentOptions.SyncInterval;
			}
		}
	}

	private static async Task UploadAsync(string relativePath, CancellationToken cancellationToken) {
		if (Client == null || CurrentOptions == null || CurrentOptions.ReadOnly) {
			return;
		}

		string localPath = GetLocalPath(relativePath);
		FileInfo fileInfo = new(localPath);

		if (!fileInfo.Exists) {
			return;
		}

		// Do not attempt to transfer files that are still being written to
		fileInfo.Refresh();

		if (fileInfo.Length == 0) {
			return;
		}

		if (TryGetSynced(relativePath, out FileState state) && (state.Ticks == fileInfo.LastWriteTimeUtc.Ticks) && (state.Length == fileInfo.Length)) {
			return;
		}

		try {
			PutObjectRequest request = new() {
				BucketName = CurrentOptions.Bucket,
				FilePath = localPath,
				Key = GetRemoteKey(relativePath),
				// We always know the exact length, and aws-chunked bodies are not supported by all S3-compatible gateways
				UseChunkEncoding = false
			};

			if (!string.IsNullOrEmpty(CurrentOptions.StorageClass)) {
				request.StorageClass = new S3StorageClass(CurrentOptions.StorageClass);
			}

			if (!string.IsNullOrEmpty(CurrentOptions.EncryptionMethod)) {
				request.ServerSideEncryptionMethod = new ServerSideEncryptionMethod(CurrentOptions.EncryptionMethod);

				if (!string.IsNullOrEmpty(CurrentOptions.KMSKeyID)) {
					request.ServerSideEncryptionKeyManagementServiceKeyId = CurrentOptions.KMSKeyID;
				}
			}

			PutObjectResponse response = await Client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);

			RecordSynced(relativePath, fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length, response.ETag);

			ASF.ArchiLogger.LogGenericInfo($"{LogPrefix}Uploaded {relativePath}");
		} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		} catch (Exception e) {
			// Retry on the next synchronisation round
			DirtyFiles[relativePath] = 0;

			ASF.ArchiLogger.LogGenericWarningException(e);
		}
	}

	private static async Task DeleteAsync(string relativePath, CancellationToken cancellationToken) {
		if (Client == null || CurrentOptions == null || CurrentOptions.ReadOnly) {
			return;
		}

		try {
			await Client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = CurrentOptions.Bucket, Key = GetRemoteKey(relativePath) }, cancellationToken).ConfigureAwait(false);

			lock (SyncedFiles) {
				SyncedFiles.Remove(relativePath);
			}
		} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericWarningException(e);
		}
	}

	private static Dictionary<string, LocalFile> EnumerateLocalFiles() {
		Dictionary<string, LocalFile> result = new(StringComparer.Ordinal);

		if (!Directory.Exists(ConfigDirectory)) {
			return result;
		}

		foreach (string filePath in Directory.EnumerateFiles(ConfigDirectory, "*", SearchOption.AllDirectories)) {
			string? relativePath = TryGetRelativePath(filePath);

			if (relativePath == null || ShouldIgnore(relativePath) || EnvironmentManagedFiles.ContainsKey(relativePath)) {
				continue;
			}

			try {
				FileInfo fileInfo = new(filePath);

				result[relativePath] = new LocalFile(fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length);
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericDebuggingException(e);
			}
		}

		return result;
	}

	private static string GetLocalPath(string relativePath) {
		ArgumentException.ThrowIfNullOrEmpty(relativePath);

		return Path.Combine(ConfigDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
	}

	private static string GetRemoteKey(string relativePath) {
		ArgumentException.ThrowIfNullOrEmpty(relativePath);

		string prefix = CurrentOptions?.Prefix ?? string.Empty;

		return string.IsNullOrEmpty(prefix) ? relativePath : $"{prefix}/{relativePath}";
	}

	private static bool IsSafeRelativePath(string relativePath) {
		ArgumentException.ThrowIfNullOrEmpty(relativePath);

		if (relativePath.Contains('\\', StringComparison.Ordinal) || Path.IsPathRooted(relativePath)) {
			return false;
		}

		foreach (string segment in relativePath.Split('/')) {
			if (string.IsNullOrEmpty(segment) || segment.Equals(".", StringComparison.Ordinal) || segment.Equals("..", StringComparison.Ordinal)) {
				return false;
			}
		}

		return true;
	}

	private static bool ShouldIgnore(string relativePath) {
		ArgumentException.ThrowIfNullOrEmpty(relativePath);

		return relativePath.Equals(".gitkeep", StringComparison.OrdinalIgnoreCase) || relativePath.EndsWith("/.gitkeep", StringComparison.OrdinalIgnoreCase) || relativePath.Equals(SharedInfo.GlobalCrashFileName, StringComparison.OrdinalIgnoreCase) || relativePath.EndsWith(".s3tmp", StringComparison.OrdinalIgnoreCase) || relativePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || relativePath.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || relativePath.StartsWith("logs/", StringComparison.OrdinalIgnoreCase);
	}

	private static string? TryGetRelativePath(string filePath) {
		if (string.IsNullOrEmpty(filePath)) {
			return null;
		}

		string fullPath = Path.GetFullPath(filePath);
		string rootPath = Path.GetFullPath(ConfigDirectory);

		if (!rootPath.EndsWith(Path.DirectorySeparatorChar, StringComparison.Ordinal)) {
			rootPath += Path.DirectorySeparatorChar;
		}

		if (!fullPath.StartsWith(rootPath, StringComparison.Ordinal)) {
			return null;
		}

		string relativePath = fullPath[rootPath.Length..].Replace(Path.DirectorySeparatorChar, '/');

		return IsSafeRelativePath(relativePath) ? relativePath : null;
	}

	private static void TryDelete(string filePath) {
		ArgumentException.ThrowIfNullOrEmpty(filePath);

		try {
			if (File.Exists(filePath)) {
				File.Delete(filePath);
			}
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericDebuggingException(e);
		}
	}

	private sealed record LocalFile(long Ticks, long Length);

	private sealed record Options(string Bucket, string Prefix, string? Endpoint, string Region, string? AccessKey, string? SecretKey, string? SessionToken, bool ForcePathStyle, bool ReadOnly, bool MirrorDeletes, string? EncryptionMethod, string? KMSKeyID, string? StorageClass, TimeSpan SyncInterval);

	private sealed record RemoteFile(DateTime LastModifiedUtc, string? ETag, long Length);

	private readonly record struct FileState(long Ticks, long Length, string? ETag);
}