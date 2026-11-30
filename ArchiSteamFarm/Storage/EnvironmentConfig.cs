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
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Helpers;
using ArchiSteamFarm.Steam.Storage;

namespace ArchiSteamFarm.Storage;

/// <summary>
///     Allows configuring ASF entirely through environment variables, which is required for setups without any kind of
///     persistent configuration mount (e.g. stateless containers backed by <see cref="S3ConfigStorage" />).
/// </summary>
internal static class EnvironmentConfig {
	internal const string BotsConfigVariable = "ASF_BOTS_JSON";
	internal const string BotConfigVariablePrefix = "ASF_BOT_";
	internal const string BotConfigVariableSuffix = "_JSON";
	internal const string BotSteamPasswordVariableSuffix = "_STEAM_PASSWORD";
	internal const string GlobalConfigVariable = "ASF_GLOBAL_CONFIG_JSON";
	internal const string IPCConfigVariable = "ASF_IPC_CONFIG_JSON";

	// Map of environment variables to GlobalConfig property names, used for the most common (and secret) settings.
	// Those take precedence over both the config file and ASF_GLOBAL_CONFIG_JSON, as they're the most explicit ones.
	private static readonly FrozenDictionary<string, string> BooleanAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
		{ "ASF_AUTO_RESTART", nameof(GlobalConfig.AutoRestart) },
		{ "ASF_DEBUG", nameof(GlobalConfig.Debug) },
		{ "ASF_FILTER_BAD_BOTS", nameof(GlobalConfig.FilterBadBots) },
		{ "ASF_HEADLESS", nameof(GlobalConfig.Headless) },
		{ "ASF_IPC", nameof(GlobalConfig.IPC) },
		{ "ASF_SHUTDOWN_IF_POSSIBLE", nameof(GlobalConfig.ShutdownIfPossible) }
	}.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenDictionary<string, string> NumberAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
		{ "ASF_CONNECTION_TIMEOUT", nameof(GlobalConfig.ConnectionTimeout) },
		{ "ASF_FARMING_DELAY", nameof(GlobalConfig.FarmingDelay) },
		{ "ASF_IDLE_FARMING_PERIOD", nameof(GlobalConfig.IdleFarmingPeriod) },
		{ "ASF_INVENTORY_LIMITER_DELAY", nameof(GlobalConfig.InventoryLimiterDelay) },
		{ "ASF_LOGIN_LIMITER_DELAY", nameof(GlobalConfig.LoginLimiterDelay) },
		{ "ASF_MAX_FARMING_TIME", nameof(GlobalConfig.MaxFarmingTime) },
		{ "ASF_MAX_TRADE_HOLD_DURATION", nameof(GlobalConfig.MaxTradeHoldDuration) },
		{ "ASF_STEAM_OWNER_ID", nameof(GlobalConfig.SteamOwnerID) },
		{ "ASF_UPDATE_PERIOD", nameof(GlobalConfig.UpdatePeriod) },
		{ "ASF_WEB_LIMITER_DELAY", nameof(GlobalConfig.WebLimiterDelay) }
	}.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenDictionary<string, string> StringAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
		{ "ASF_COMMAND_PREFIX", nameof(GlobalConfig.CommandPrefix) },
		{ "ASF_CURRENT_CULTURE", nameof(GlobalConfig.CurrentCulture) },
		{ "ASF_DEFAULT_BOT", nameof(GlobalConfig.DefaultBot) },
		{ "ASF_IPC_PASSWORD", nameof(GlobalConfig.IPCPassword) },
		{ "ASF_STEAM_MESSAGE_PREFIX", nameof(GlobalConfig.SteamMessagePrefix) },
		{ "ASF_WEB_PROXY", nameof(GlobalConfig.WebProxy) }
	}.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

	private static readonly Lazy<bool> IPCPasswordFromEnvironment = new(CheckIPCPasswordFromEnvironment);

	private static readonly JsonDocumentOptions ParseOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

	internal static void ApplyOverrides(JsonObject target, JsonNode overrides) {
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(overrides);

		if (overrides is not JsonObject overridesObject) {
			throw new ArgumentException(nameof(overrides) + " is not a JSON object", nameof(overrides));
		}

		Merge(target, overridesObject);
	}

	/// <summary>
	///     Merges the provided overrides into the given JSON text, returning the updated JSON text. Any invalid JSON is
	///     reported through <see cref="System.Text.Json.JsonException" />.
	/// </summary>
	internal static string ApplyOverridesToJson(string json, JsonNode overrides) {
		ArgumentException.ThrowIfNullOrEmpty(json);
		ArgumentNullException.ThrowIfNull(overrides);

		if (JsonNode.Parse(json, null, ParseOptions) is not JsonObject baseObject) {
			throw new JsonException("config is not a JSON object");
		}

		ApplyOverrides(baseObject, overrides);

		return baseObject.ToJsonString();
	}

	/// <summary>
	///     Returns per-bot config overrides coming from <c>ASF_BOT_&lt;NAME&gt;_JSON</c> and
	///     <c>ASF_BOT_&lt;NAME&gt;_STEAM_PASSWORD</c> environment variables, or <see langword="null" /> if none apply.
	/// </summary>
	internal static JsonNode? GetBotConfigOverrides(string botName) {
		ArgumentException.ThrowIfNullOrEmpty(botName);

		string normalizedName = NormalizeBotName(botName);
		string jsonVariable = $"{BotConfigVariablePrefix}{normalizedName}{BotConfigVariableSuffix}";
		string passwordVariable = $"{BotConfigVariablePrefix}{normalizedName}{BotSteamPasswordVariableSuffix}";

		string? jsonText = Environment.GetEnvironmentVariable(jsonVariable);
		string? steamPassword = Environment.GetEnvironmentVariable(passwordVariable);

		if (string.IsNullOrWhiteSpace(jsonText) && string.IsNullOrEmpty(steamPassword)) {
			return null;
		}

		JsonObject result = new();

		if (!string.IsNullOrWhiteSpace(jsonText)) {
			if (TryParseObject(jsonText, jsonVariable, out JsonObject? parsed)) {
				Merge(result, parsed);
			} else {
				return null;
			}
		}

		if (!string.IsNullOrEmpty(steamPassword)) {
			result[nameof(BotConfig.SteamPassword)] = steamPassword;
			result[nameof(BotConfig.PasswordFormat)] = (int) ECryptoMethod.PlainText;
		}

		return result;
	}

	/// <summary>
	///     Returns global config overrides coming from <c>ASF_GLOBAL_CONFIG_JSON</c> and the documented environment
	///     variable aliases, or <see langword="null" /> if none apply.
	/// </summary>
	internal static JsonNode? GetGlobalConfigOverrides() {
		JsonObject? result = null;

		string? jsonText = Environment.GetEnvironmentVariable(GlobalConfigVariable);

		if (!string.IsNullOrWhiteSpace(jsonText)) {
			if (TryParseObject(jsonText, GlobalConfigVariable, out JsonObject? parsed)) {
				result = parsed;
			} else {
				return null;
			}
		}

		foreach ((string variable, string property) in BooleanAliases) {
			string? value = Environment.GetEnvironmentVariable(variable);

			if (string.IsNullOrEmpty(value)) {
				continue;
			}

			if (!TryParseBoolean(value, out bool parsedValue)) {
				ASF.ArchiLogger.LogGenericWarning($"{variable} has invalid boolean value, ignoring");

				continue;
			}

			result ??= new JsonObject();
			result[property] = parsedValue;
		}

		foreach ((string variable, string property) in NumberAliases) {
			string? value = Environment.GetEnvironmentVariable(variable);

			if (string.IsNullOrEmpty(value)) {
				continue;
			}

			if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedValue)) {
				ASF.ArchiLogger.LogGenericWarning($"{variable} has invalid number value, ignoring");

				continue;
			}

			result ??= new JsonObject();
			result[property] = parsedValue;
		}

		foreach ((string variable, string property) in StringAliases) {
			string? value = Environment.GetEnvironmentVariable(variable);

			if (value == null) {
				continue;
			}

			result ??= new JsonObject();
			result[property] = value;

			if (variable.Equals("ASF_IPC_PASSWORD", StringComparison.OrdinalIgnoreCase)) {
				// Plain text password provided through the environment, we can't have anything else here
				result[nameof(GlobalConfig.IPCPasswordFormat)] = (int) EHashingMethod.PlainText;
			}
		}

		return result;
	}

	/// <summary>
	///     Materializes config files that are provided purely through the environment, as ASF expects them to exist on
	///     the filesystem. Currently this covers <c>IPC.config</c> (<c>ASF_IPC_CONFIG_JSON</c>) and bot configs
	///     (<c>ASF_BOTS_JSON</c>). Files created here are reported through <paramref name="envManagedFiles" /> so that
	///     <see cref="S3ConfigStorage" /> does not push them back to the bucket.
	/// </summary>
	internal static async Task<bool> MaterializeAsync(string configDirectory, ICollection<string> envManagedFiles, CancellationToken cancellationToken = default) {
		ArgumentException.ThrowIfNullOrEmpty(configDirectory);
		ArgumentNullException.ThrowIfNull(envManagedFiles);

		string ipcConfigPath = Path.Combine(configDirectory, SharedInfo.IPCConfigFile);
		string? ipcConfigText = Environment.GetEnvironmentVariable(IPCConfigVariable);

		if (!string.IsNullOrWhiteSpace(ipcConfigText)) {
			if (!TryParseObject(ipcConfigText, IPCConfigVariable, out JsonObject? parsedIPCConfig)) {
				return false;
			}

			if (!File.Exists(ipcConfigPath)) {
				try {
					await File.WriteAllTextAsync(ipcConfigPath, parsedIPCConfig.ToJsonString(), cancellationToken).ConfigureAwait(false);
				} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
					throw;
				} catch (Exception e) {
					ASF.ArchiLogger.LogGenericException(e);

					return false;
				}
			}

			envManagedFiles.Add(ipcConfigPath);
		}

		string? botsText = Environment.GetEnvironmentVariable(BotsConfigVariable);

		if (string.IsNullOrWhiteSpace(botsText)) {
			return true;
		}

		if (!TryParseObject(botsText, BotsConfigVariable, out JsonObject? bots)) {
			return false;
		}

		foreach ((string botName, JsonNode? botNode) in bots) {
			if (botNode is not JsonObject botConfig) {
				ASF.ArchiLogger.LogGenericError($"{BotsConfigVariable}: {botName} is not a valid JSON object");

				return false;
			}

			if (string.IsNullOrWhiteSpace(botName) || botName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || (botName == nameof(ASF))) {
				ASF.ArchiLogger.LogGenericError($"{BotsConfigVariable}: {botName} is not a valid bot name");

				return false;
			}

			string botConfigPath = Path.Combine(configDirectory, botName + SharedInfo.JsonConfigExtension);

			try {
				await File.WriteAllTextAsync(botConfigPath, botConfig.ToJsonString(), cancellationToken).ConfigureAwait(false);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw;
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericException(e);

				return false;
			}

			envManagedFiles.Add(botConfigPath);
		}

		return true;
	}

	/// <summary>
	///     Tells whether the IPC password has been provided through the environment, in which case it must never be
	///     written back to the config file (and therefore never be pushed to the bucket).
	/// </summary>
	internal static bool IsIPCPasswordProvidedByEnvironment() => IPCPasswordFromEnvironment.Value;

	internal static bool IsBotPasswordProvidedByEnvironment(string botName) {
		ArgumentException.ThrowIfNullOrEmpty(botName);

		string normalizedName = NormalizeBotName(botName);

		if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable($"{BotConfigVariablePrefix}{normalizedName}{BotSteamPasswordVariableSuffix}"))) {
			return true;
		}

		string? jsonText = Environment.GetEnvironmentVariable($"{BotConfigVariablePrefix}{normalizedName}{BotConfigVariableSuffix}");

		if (string.IsNullOrWhiteSpace(jsonText)) {
			return false;
		}

		return JsonNode.Parse(jsonText, null, ParseOptions) is JsonObject jsonObject && (jsonObject[nameof(BotConfig.SteamPassword)] != null);
	}

	internal static string NormalizeBotName(string botName) {
		ArgumentException.ThrowIfNullOrEmpty(botName);

		string result = botName.ToUpperInvariant().Replace('-', '_').Replace('.', '_').Replace(' ', '_');

		return result;
	}

	[SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
	internal static bool TryParseObject(string json, string source, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JsonObject? result) {
		ArgumentException.ThrowIfNullOrEmpty(json);
		ArgumentException.ThrowIfNullOrEmpty(source);

		result = null;

		try {
			result = JsonNode.Parse(json, null, ParseOptions) as JsonObject ?? throw new JsonException("not a JSON object");

			return true;
		} catch (JsonException e) {
			ASF.ArchiLogger.LogGenericError($"{source} is not a valid JSON object: {e.Message}");

			return false;
		}
	}

	private static void Merge(JsonObject target, JsonObject source) {
		foreach ((string key, JsonNode? value) in source) {
			if (value == null) {
				target.Remove(key);

				continue;
			}

			if (value is JsonObject sourceChild && target[key] is JsonObject targetChild) {
				Merge(targetChild, sourceChild);

				continue;
			}

			target[key] = value.DeepClone();
		}
	}

	private static bool CheckIPCPasswordFromEnvironment() {
		if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASF_IPC_PASSWORD"))) {
			return true;
		}

		string? jsonText = Environment.GetEnvironmentVariable(GlobalConfigVariable);

		if (string.IsNullOrWhiteSpace(jsonText)) {
			return false;
		}

		return JsonNode.Parse(jsonText, null, ParseOptions) is JsonObject jsonObject && (jsonObject[nameof(GlobalConfig.IPCPassword)] != null);
	}

	private static bool TryParseBoolean(string value, out bool result) {
		ArgumentException.ThrowIfNullOrEmpty(value);

		switch (value.ToUpperInvariant()) {
			case "1" or "TRUE" or "YES" or "ON":
				result = true;

				return true;
			case "0" or "FALSE" or "NO" or "OFF":
				result = false;

				return true;
			default:
				result = false;

				return false;
		}
	}
}