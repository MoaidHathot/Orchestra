using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Orchestra.Engine.Serialization;
using YamlDotNet.Serialization;

namespace Orchestra.Engine;

public static class OrchestrationParser
{
	/// <summary>
	/// Default step type parser registry with built-in step types.
	/// </summary>
	private static readonly StepTypeParserRegistry s_defaultParserRegistry = CreateDefaultParserRegistry();

	private static readonly StepParseContext s_defaultContext = new(BaseDirectory: null);

	private static readonly JsonSerializerOptions s_options = CreateOptions(s_defaultParserRegistry, s_defaultContext, globalMcps: true);
	private static readonly JsonSerializerOptions s_mcpOptions = new(s_options)
	{
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	/// <summary>
	/// Creates a <see cref="StepTypeParserRegistry"/> pre-populated with all built-in step type parsers.
	/// Use this as a base when registering custom step type parsers.
	/// </summary>
	public static StepTypeParserRegistry CreateDefaultParserRegistry()
	{
		return new StepTypeParserRegistry()
			.Register(new PromptStepTypeParser())
			.Register(new DecisionStepTypeParser())
			.Register(new HttpStepTypeParser())
			.Register(new TransformStepTypeParser())
			.Register(new CommandStepTypeParser())
			.Register(new ScriptStepTypeParser())
			.Register(new OrchestrationStepTypeParser())
			.Register(new ApprovalStepTypeParser());
	}

	private static JsonSerializerOptions CreateOptions(StepTypeParserRegistry parserRegistry, StepParseContext context, bool globalMcps = false)
	{
		return new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			Converters =
			{
				new OrchestrationStepConverter(parserRegistry, context),
				new AgentPoolConfigConverter(),
				new McpConverter(context, globalMcps),
				new TriggerConfigConverter(),
				new HookEventTypeJsonConverter(),
				new HookStepSelectionJsonConverter(),
				new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
			},
		};
	}

	public static Orchestration ParseOrchestration(string json, Mcp[] availableMcps)
		=> ParseOrchestration(json, availableMcps, s_defaultParserRegistry);

	private static string HashDocument(string json) => Convert.ToHexStringLower(
		System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));

	/// <summary>
	/// Parses orchestration JSON using a custom step type parser registry.
	/// Use this overload when you have registered custom step types.
	/// </summary>
	public static Orchestration ParseOrchestration(string json, Mcp[] availableMcps, StepTypeParserRegistry parserRegistry)
	{
		var variables = ExtractVariables(json);
		var context = new StepParseContext(BaseDirectory: null, Variables: variables);
		var options = CreateOptions(parserRegistry, context);

		var orchestration = JsonSerializer.Deserialize<Orchestration>(json, options)
			?? throw new InvalidOperationException("Failed to deserialize orchestration JSON.");

		HookDefinitionResolver.ApplyBaseDirectory(orchestration.Hooks, baseDirectory: null);
		orchestration.DefinitionHash = HashDocument(json);
		ResolveStepMcps(orchestration, availableMcps);
		return orchestration;
	}

	public static Orchestration ParseOrchestrationFile(string path, Mcp[] availableMcps)
	{
		return ParseOrchestrationFileCore(path, sourcePath: null, availableMcps, s_defaultParserRegistry);
	}

	/// <summary>Parses a prospective document with the same source-relative semantics as a file.</summary>
	public static Orchestration ParseOrchestrationDocument(string json, string sourcePath, Mcp[] availableMcps)
	{
		var baseDirectory = GetBaseDirectory(sourcePath, null);
		var context = new StepParseContext(BaseDirectory: baseDirectory, Variables: ExtractVariables(json));
		var result = JsonSerializer.Deserialize<Orchestration>(json, CreateOptions(s_defaultParserRegistry, context))
			?? throw new InvalidOperationException("Failed to deserialize orchestration JSON.");
		ApplySourcePath(result, sourcePath, null);
		result.DefinitionHash = HashDocument(json);
		HookDefinitionResolver.ApplyBaseDirectory(result.Hooks, baseDirectory);
		ResolveStepMcps(result, availableMcps);
		return result;
	}

	/// <summary>
	/// Parses an orchestration file while resolving relative references from an original source path.
	/// Use this when <paramref name="path"/> points at a managed copy of an orchestration file.
	/// </summary>
	public static Orchestration ParseOrchestrationFile(string path, string? sourcePath, Mcp[] availableMcps)
	{
		return ParseOrchestrationFileCore(path, sourcePath, availableMcps, s_defaultParserRegistry);
	}

	/// <summary>
	/// Parses orchestration file using a custom step type parser registry.
	/// </summary>
	public static Orchestration ParseOrchestrationFile(string path, Mcp[] availableMcps, StepTypeParserRegistry parserRegistry)
	{
		return ParseOrchestrationFileCore(path, sourcePath: null, availableMcps, parserRegistry);
	}

	/// <summary>
	/// Parses an orchestration file using a custom step type parser registry while resolving
	/// relative references from an original source path.
	/// </summary>
	public static Orchestration ParseOrchestrationFile(string path, string? sourcePath, Mcp[] availableMcps, StepTypeParserRegistry parserRegistry)
	{
		return ParseOrchestrationFileCore(path, sourcePath, availableMcps, parserRegistry);
	}

	private static Orchestration ParseOrchestrationFileCore(
		string path,
		string? sourcePath,
		Mcp[] availableMcps,
		StepTypeParserRegistry parserRegistry)
	{
		var json = ReadAsJson(path);
		var variables = ExtractVariables(json);
		var baseDirectory = GetBaseDirectory(path, sourcePath);
		var context = new StepParseContext(BaseDirectory: baseDirectory, Variables: variables);
		var options = CreateOptions(parserRegistry, context);

		var orchestration = JsonSerializer.Deserialize<Orchestration>(json, options)
			?? throw new InvalidOperationException("Failed to deserialize orchestration JSON.");
		ApplySourcePath(orchestration, path, sourcePath);
		orchestration.DefinitionHash = HashDocument(json);

		HookDefinitionResolver.ApplyBaseDirectory(orchestration.Hooks, baseDirectory);
		ResolveStepMcps(orchestration, availableMcps);
		return orchestration;
	}

	/// <summary>
	/// Parses orchestration structure without resolving MCP references.
	/// Useful for metadata extraction (e.g., folder scan) where MCP configs are unavailable.
	/// </summary>
	public static Orchestration ParseOrchestrationMetadataOnly(string json)
		=> ParseOrchestrationMetadataOnly(json, sourcePath: null);

	/// <summary>Parses a captured document without reopening its source file or resolving MCP names.</summary>
	public static Orchestration ParseOrchestrationMetadataOnly(string json, string? sourcePath)
	{
		var baseDirectory = sourcePath is null ? null : GetBaseDirectory(sourcePath, null);
		var context = new StepParseContext(BaseDirectory: baseDirectory, MetadataOnly: true);
		var options = CreateOptions(s_defaultParserRegistry, context);

		var orchestration = JsonSerializer.Deserialize<Orchestration>(json, options)
			?? throw new InvalidOperationException("Failed to deserialize orchestration JSON.");

		if (sourcePath is not null)
			ApplySourcePath(orchestration, sourcePath, null);
		HookDefinitionResolver.ApplyBaseDirectory(orchestration.Hooks, baseDirectory);
		return orchestration;
	}

	/// <summary>
	/// Parses orchestration structure from file without resolving MCP references.
	/// </summary>
	public static Orchestration ParseOrchestrationFileMetadataOnly(string path)
	{
		return ParseOrchestrationFileMetadataOnly(path, sourcePath: null);
	}

	/// <summary>
	/// Parses orchestration structure from file without resolving MCP references while resolving
	/// relative references from an original source path.
	/// </summary>
	public static Orchestration ParseOrchestrationFileMetadataOnly(string path, string? sourcePath)
	{
		var json = ReadAsJson(path);
		var baseDirectory = GetBaseDirectory(path, sourcePath);
		var context = new StepParseContext(BaseDirectory: baseDirectory, MetadataOnly: true);
		var options = CreateOptions(s_defaultParserRegistry, context);

		var orchestration = JsonSerializer.Deserialize<Orchestration>(json, options)
			?? throw new InvalidOperationException("Failed to deserialize orchestration JSON.");
		ApplySourcePath(orchestration, path, sourcePath);

		HookDefinitionResolver.ApplyBaseDirectory(orchestration.Hooks, baseDirectory);
		return orchestration;
	}

	private static void ApplySourcePath(Orchestration orchestration, string path, string? sourcePath)
	{
		var effectivePath = string.IsNullOrWhiteSpace(sourcePath) ? path : sourcePath;
		var fullPath = Path.GetFullPath(effectivePath);
		orchestration.SourcePath = fullPath;
		orchestration.SourceDirectory = Path.GetDirectoryName(fullPath);
	}

	public static Mcp[] ParseMcps(string json)
	{
		var doc = JsonSerializer.Deserialize<McpConfigDocument>(json, s_mcpOptions)
			?? throw new InvalidOperationException("Failed to deserialize MCP JSON.");

		return doc.Mcps;
	}

	public static Mcp[] ParseMcpFile(string path)
	{
		var json = File.ReadAllText(path);
		// Expand `${VAR}` and `"env:VAR"` references *before* deserialization so
		// fields like `arguments[]` and `environment{}` carry resolved values into
		// the spawned stdio child. Without this pass, literal `${TENANT_ID}` leaks
		// into the child process command line, which then silently fails to
		// authenticate. Missing variables throw — see EnvironmentVariableExpander.
		json = EnvironmentVariableExpander.Expand(json, path);
		return ParseMcps(json);
	}

	/// <summary>Connection diagnostics should not require credentials or environment variables for unrelated servers.</summary>
	public static Mcp ParseNamedMcpFile(string path, string name)
	{
		using var document = JsonDocument.Parse(File.ReadAllText(path), new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
		var entries = document.RootElement.GetProperty("mcps").EnumerateArray().Where(e => e.TryGetProperty("name", out var n)
			&& string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
		if (entries.Length != 1) throw new ArgumentException($"Expected one MCP named '{name}' in {path}, found {entries.Length}.");
		return ParseMcps(EnvironmentVariableExpander.Expand("{\"mcps\":[" + entries[0].GetRawText() + "]}", path)).Single();
	}

	private sealed class McpConfigDocument
	{
		public required Mcp[] Mcps { get; init; }
	}

	private sealed class AgentPoolConfigConverter : JsonConverter<AgentPoolConfig>
	{
		public override AgentPoolConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			using var doc = JsonDocument.ParseValue(ref reader);
			var root = doc.RootElement;

			return new AgentPoolConfig
			{
				MinInstances = ReadOptionalNonNegativeInt(root, "minInstances"),
				MaxInstances = ReadOptionalPositiveInt(root, "maxInstances"),
				MaxSessionsPerInstance = ReadOptionalPositiveInt(root, "maxSessionsPerInstance"),
				IdleTimeoutSeconds = ReadOptionalNonNegativeInt(root, "idleTimeoutSeconds"),
			};
		}

		public override void Write(Utf8JsonWriter writer, AgentPoolConfig value, JsonSerializerOptions options)
		{
			writer.WriteStartObject();
			if (value.MinInstances.HasValue)
				writer.WriteNumber("minInstances", value.MinInstances.Value);
			if (value.MaxInstances.HasValue)
				writer.WriteNumber("maxInstances", value.MaxInstances.Value);
			if (value.MaxSessionsPerInstance.HasValue)
				writer.WriteNumber("maxSessionsPerInstance", value.MaxSessionsPerInstance.Value);
			if (value.IdleTimeoutSeconds.HasValue)
				writer.WriteNumber("idleTimeoutSeconds", value.IdleTimeoutSeconds.Value);
			writer.WriteEndObject();
		}

		private static int? ReadOptionalPositiveInt(JsonElement root, string propertyName)
		{
			var value = ReadOptionalNonNegativeInt(root, propertyName);
			if (value is <= 0)
				throw new JsonException($"agentPool.{propertyName} must be greater than 0.");
			return value;
		}

		private static int? ReadOptionalNonNegativeInt(JsonElement root, string propertyName)
		{
			if (!root.TryGetProperty(propertyName, out var prop))
				return null;

			var value = prop.GetInt32();
			if (value < 0)
				throw new JsonException($"agentPool.{propertyName} must be 0 or greater.");
			return value;
		}
	}

	private static void ResolveStepMcps(Orchestration orchestration, Mcp[] availableMcps)
	{
		// Merge global MCPs with inline MCPs from the orchestration.
		// Inline MCPs take priority on name conflicts (override global definitions).
		// This allows orchestrations to shadow a global MCP with a custom inline version.
		var lookup = new Dictionary<string, Mcp>(StringComparer.OrdinalIgnoreCase);
		foreach (var mcp in availableMcps)
			lookup[mcp.Name] = mcp; // global MCPs first
		foreach (var mcp in orchestration.Mcps)
			lookup[mcp.Name] = mcp; // inline overrides global

		foreach (var step in orchestration.Steps)
		{
			if (step is PromptOrchestrationStep promptStep)
			{
				// Resolve MCPs for the step itself
				if (promptStep.McpNames.Length > 0)
				{
					promptStep.Mcps = ResolveMcpNames(promptStep.McpNames, step.Name, lookup);
				}

				// Resolve MCPs for each subagent
				foreach (var subagent in promptStep.Subagents)
				{
					if (subagent.McpNames.Length > 0)
					{
						subagent.Mcps = ResolveMcpNames(
							subagent.McpNames,
							$"{step.Name}/subagent:{subagent.Name}",
							lookup);
					}
				}
			}
		}
	}

	private static Mcp[] ResolveMcpNames(string[] mcpNames, string context, Dictionary<string, Mcp> lookup)
	{
		var resolved = new Mcp[mcpNames.Length];
		for (var i = 0; i < mcpNames.Length; i++)
		{
			var name = mcpNames[i];
			if (!lookup.TryGetValue(name, out var mcp))
				throw new InvalidOperationException(
					$"MCP '{name}' referenced by '{context}' is not defined in MCP configuration.");
			resolved[i] = mcp;
		}
		return resolved;
	}

	private sealed class McpConverter(StepParseContext context, bool globalMcps) : JsonConverter<Mcp>
	{
		public override Mcp Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			using var doc = JsonDocument.ParseValue(ref reader);
			var root = doc.RootElement;

			var type = root.TryGetProperty("type", out var typeProp)
				? Enum.Parse<McpType>(typeProp.GetString()!, ignoreCase: true)
				: throw new JsonException("Missing 'type' property on MCP entry.");

			var name = root.GetProperty("name").GetString()!;
			var hasAuth = root.TryGetProperty("auth", out var auth);
			var hasTools = root.TryGetProperty("allowedTools", out var tools);
			var hasDeferred = root.TryGetProperty("connectOnFirstUse", out var deferred);
			if (hasDeferred && (!globalMcps || type != McpType.Local || deferred.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
				throw new JsonException($"MCP '{name}': connectOnFirstUse must be a boolean on a local connection in orchestra.mcp.json.");
			if ((hasAuth || hasTools) && (!globalMcps || type != McpType.Remote))
				throw new JsonException($"MCP '{name}': auth and allowedTools belong on a remote connection in orchestra.mcp.json. Reference it by name in the workflow.");

			// Optional per-server timeout (seconds). Allows YAML authors to configure long
			// timeouts for MCP servers that host long-running tools (e.g., orchestra MCP's
			// invoke_orchestration in sync mode).
			//
			// Two forms are accepted:
			//   - Numeric literal: `timeoutSeconds: 3600` — parsed directly into Mcp.Timeout.
			//   - Template string: `timeoutSeconds: "{{param.x}}"` or
			//     `"{{validate-inputs.output.controllerMcpTimeoutSeconds}}"` — captured in
			//     Mcp.TimeoutTemplate and resolved per-step at execution time by
			//     TemplateResolver.ResolveStaticMcp. This is the path that lets a step
			//     compute the MCP transport budget at runtime (e.g. when a preceding
			//     Script step emits the derived budget after input validation).
			TimeSpan? timeout = null;
			string? timeoutTemplate = null;
			if (root.TryGetProperty("timeoutSeconds", out var ts))
			{
				if (ts.ValueKind == JsonValueKind.Number)
				{
					var seconds = ts.GetDouble();
					if (seconds > 0)
						timeout = TimeSpan.FromSeconds(seconds);
				}
				else if (ts.ValueKind == JsonValueKind.String)
				{
					var raw = ts.GetString();
					if (!string.IsNullOrWhiteSpace(raw))
					{
						// If the string is a plain integer literal (e.g. "300"), eagerly parse
						// it as a number so we behave identically to the numeric form. Otherwise
						// treat it as a template expression to be resolved at step execution.
						if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
								System.Globalization.CultureInfo.InvariantCulture, out var literal)
							&& literal > 0
							&& !raw!.Contains("{{", StringComparison.Ordinal))
						{
							timeout = TimeSpan.FromSeconds(literal);
						}
						else
						{
							timeoutTemplate = raw;
						}
					}
				}
				else if (ts.ValueKind != JsonValueKind.Null && ts.ValueKind != JsonValueKind.Undefined)
				{
					throw new JsonException(
						$"MCP entry '{name}' has an invalid 'timeoutSeconds' value. Expected a positive number " +
						$"or a template-string expression (e.g. \"{{{{param.foo}}}}\" or " +
						$"\"{{{{stepName.output.foo}}}}\").");
				}
			}

			Mcp result = type switch
			{
				McpType.Local => new LocalMcp
				{
					Name = name,
					Type = McpType.Local,
					Command = root.GetProperty("command").GetString()!,
					Arguments = root.TryGetProperty("arguments", out var args)
						? args.EnumerateArray().Select(e => e.GetString()!).ToArray()
						: [],
					WorkingDirectory = ResolveWorkingDirectory(root, context),
					Environment = ReadEnvironment(root, name),
					ConnectOnFirstUse = hasDeferred ? deferred.GetBoolean() : null,
					Timeout = timeout,
					TimeoutTemplate = timeoutTemplate,
				},
				McpType.Remote => new RemoteMcp
				{
					Name = name,
					Type = McpType.Remote,
					Endpoint = root.GetProperty("endpoint").GetString()!,
					Auth = hasAuth ? auth.Deserialize<EntraMcpAuth>(options) ?? throw new JsonException("auth cannot be null.") : null,
					AllowedTools = hasTools ? tools.Deserialize<string[]>(options) ?? throw new JsonException("allowedTools cannot be null.") : null,
					Headers = root.TryGetProperty("headers", out var headers)
						? headers.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
						: [],
					Timeout = timeout,
					TimeoutTemplate = timeoutTemplate,
				},
				_ => throw new JsonException($"Unknown MCP type: '{type}'."),
			};
			if (result is RemoteMcp remote) EntraMcpAuth.ValidateManagedConnection(remote);
			return result;
		}

		public override void Write(Utf8JsonWriter writer, Mcp value, JsonSerializerOptions options)
		{
			JsonSerializer.Serialize(writer, value, value.GetType(), options);
		}

		private static string? ResolveWorkingDirectory(JsonElement root, StepParseContext context)
		{
			return root.TryGetProperty("workingDirectory", out var wd) && wd.GetString() is { } workingDirectory
				? PromptStepTypeParser.ResolvePathRelativeToBaseDirectory(workingDirectory, context)
				: null;
		}

		/// <summary>
		/// Reads the optional <c>environment</c> object on a local MCP entry into an
		/// <see cref="IReadOnlyDictionary{TKey,TValue}"/>. Values must be strings (template
		/// expressions like <c>{{env.X}}</c> are kept as raw text and resolved by the
		/// executor at step-launch time). Returns <c>null</c> when the field is absent,
		/// null, an empty object, or any non-object value — the runtime then falls back
		/// to the inherited process environment.
		/// </summary>
		private static IReadOnlyDictionary<string, string>? ReadEnvironment(JsonElement root, string mcpName)
		{
			if (!root.TryGetProperty("environment", out var envProp))
				return null;

			if (envProp.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
				return null;

			if (envProp.ValueKind != JsonValueKind.Object)
			{
				throw new JsonException(
					$"MCP entry '{mcpName}' has an invalid 'environment' value. Expected a JSON object " +
					$"mapping variable names to string values.");
			}

			var dict = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var prop in envProp.EnumerateObject())
			{
				if (prop.Value.ValueKind != JsonValueKind.String)
				{
					throw new JsonException(
						$"MCP entry '{mcpName}' has a non-string value for environment variable '{prop.Name}'. " +
						$"All environment values must be strings (template expressions are also strings).");
				}
				dict[prop.Name] = prop.Value.GetString()!;
			}

			return dict.Count > 0 ? dict : null;
		}
	}

	private sealed class OrchestrationStepConverter : JsonConverter<OrchestrationStep>
	{
		private readonly StepTypeParserRegistry _parserRegistry;
		private readonly StepParseContext _context;

		public OrchestrationStepConverter(StepTypeParserRegistry parserRegistry, StepParseContext context)
		{
			_parserRegistry = parserRegistry;
			_context = context;
		}

		public override OrchestrationStep Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			using var doc = JsonDocument.ParseValue(ref reader);
			var root = doc.RootElement;

			var typeName = root.TryGetProperty("type", out var typeProp)
				? typeProp.GetString()!
				: throw new JsonException("Missing 'type' property on orchestration step.");

			var step = _parserRegistry.TryParse(typeName, root, _context);
			if (step is not null)
				return step;

			throw new JsonException($"Unknown orchestration step type: '{typeName}'. No parser registered for this type.");
		}

		public override void Write(Utf8JsonWriter writer, OrchestrationStep value, JsonSerializerOptions options)
		{
			JsonSerializer.Serialize(writer, value, value.GetType(), options);
		}
	}

	/// <summary>
	/// Parses a trigger block (the JSON object under an orchestration's <c>trigger</c> key) into the
	/// matching <see cref="TriggerConfig"/> subtype. Shared by the serializer converter and by the
	/// host's persisted-trigger loader so both accept exactly the same shapes.
	/// </summary>
	/// <exception cref="JsonException">The <c>type</c> is missing or unknown.</exception>
	public static TriggerConfig ParseTriggerConfig(JsonElement root)
		=> TriggerConfigConverter.Parse(root);

	private sealed class TriggerConfigConverter : JsonConverter<TriggerConfig>
	{
		public override TriggerConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			using var doc = JsonDocument.ParseValue(ref reader);
			return Parse(doc.RootElement);
		}

		internal static TriggerConfig Parse(JsonElement root)
		{
			if (root.ValueKind != JsonValueKind.Object)
				throw new JsonException("Trigger configuration must be a JSON object.");

			var typeText = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
			if (string.IsNullOrWhiteSpace(typeText))
				throw new JsonException("Missing 'type' property on trigger configuration.");

			if (!Enum.TryParse<TriggerType>(typeText, ignoreCase: true, out var type))
				throw new JsonException($"Unknown trigger type: '{typeText}'.");

			var enabled = root.TryGetProperty("enabled", out var enabledProp)
				? enabledProp.GetBoolean()
				: true;

			var inputHandlerPrompt = root.TryGetProperty("inputHandlerPrompt", out var ihpProp)
				? ihpProp.GetString()
				: null;

			var inputHandlerModel = root.TryGetProperty("inputHandlerModel", out var ihmProp)
				? ihmProp.GetString()
				: null;

			return type switch
			{
				TriggerType.Scheduler => new SchedulerTriggerConfig
				{
					Type = TriggerType.Scheduler,
					Enabled = enabled,
					InputHandlerPrompt = inputHandlerPrompt,
					InputHandlerModel = inputHandlerModel,
					Cron = root.TryGetProperty("cron", out var cron) ? cron.GetString() : null,
					IntervalSeconds = root.TryGetProperty("intervalSeconds", out var interval) ? interval.GetInt32() : null,
					MaxRuns = root.TryGetProperty("maxRuns", out var maxRuns) ? maxRuns.GetInt32() : null,
				},
				TriggerType.Loop => new LoopTriggerConfig
				{
					Type = TriggerType.Loop,
					Enabled = enabled,
					InputHandlerPrompt = inputHandlerPrompt,
					InputHandlerModel = inputHandlerModel,
					DelaySeconds = root.TryGetProperty("delaySeconds", out var delay) ? delay.GetInt32() : 0,
					MaxIterations = root.TryGetProperty("maxIterations", out var maxIter) ? maxIter.GetInt32() : null,
					ContinueOnFailure = root.TryGetProperty("continueOnFailure", out var cof) && cof.GetBoolean(),
					AutoResume = root.TryGetProperty("autoResume", out var autoResume) && autoResume.GetBoolean(),
				},
				TriggerType.Webhook => new WebhookTriggerConfig
				{
					Type = TriggerType.Webhook,
					Enabled = enabled,
					InputHandlerPrompt = inputHandlerPrompt,
					InputHandlerModel = inputHandlerModel,
					Secret = root.TryGetProperty("secret", out var secret) ? secret.GetString() : null,
					MaxConcurrent = root.TryGetProperty("maxConcurrent", out var maxConc) ? maxConc.GetInt32() : 1,
					Response = root.TryGetProperty("response", out var responseProp)
						? ParseWebhookResponseConfig(responseProp)
						: null,
				},
				TriggerType.Manual => new ManualTriggerConfig
				{
					Type = TriggerType.Manual,
					Enabled = enabled,
					InputHandlerPrompt = inputHandlerPrompt,
					InputHandlerModel = inputHandlerModel,
				},
				TriggerType.Watcher => new WatcherTriggerConfig
				{
					Type = TriggerType.Watcher,
					Enabled = enabled,
					InputHandlerPrompt = inputHandlerPrompt,
					InputHandlerModel = inputHandlerModel,
					Watcher = root.TryGetProperty("watcher", out var watcherProp) ? watcherProp.GetString() : null,
					Definition = root.TryGetProperty("definition", out var definitionProp)
						? ParseWatcherDefinition(definitionProp)
						: null,
					MaxConcurrent = root.TryGetProperty("maxConcurrent", out var watcherMaxConc) ? watcherMaxConc.GetInt32() : 1,
					Catchup = root.TryGetProperty("catchup", out var catchupProp)
						? ParseWatcherCatchup(catchupProp)
						: WatcherCatchupMode.FromNow,
					Parameters = root.TryGetProperty("parameters", out var watcherParams)
						? ParseWatcherParameters(watcherParams)
						: null,
				},
				_ => throw new JsonException($"Unknown trigger type: '{type}'."),
			};
		}

		/// <summary>
		/// Captures the inline watcher definition as an independent <see cref="JsonObject"/> (a copy,
		/// not a view over the transient <see cref="JsonDocument"/>) so the host can hand it to the
		/// watcher config loader after parsing completes.
		/// </summary>
		private static JsonObject? ParseWatcherDefinition(JsonElement element)
		{
			if (element.ValueKind == JsonValueKind.Null)
				return null;

			if (element.ValueKind != JsonValueKind.Object)
				throw new JsonException("Watcher trigger 'definition' must be a JSON object.");

			return JsonNode.Parse(element.GetRawText())!.AsObject();
		}

		private static WatcherCatchupMode ParseWatcherCatchup(JsonElement element)
		{
			var text = element.GetString();
			return text?.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant() switch
			{
				null or "" or "fromnow" => WatcherCatchupMode.FromNow,
				"all" => WatcherCatchupMode.All,
				_ => throw new JsonException($"Unknown watcher catchup mode '{text}' (expected 'from-now' or 'all')."),
			};
		}

		/// <summary>
		/// Trigger parameters are string templates; scalars written without quotes in YAML/JSON are
		/// accepted and carried as their JSON text so authors can write <c>count: 3</c>.
		/// </summary>
		private static Dictionary<string, string> ParseWatcherParameters(JsonElement element)
		{
			if (element.ValueKind == JsonValueKind.Null)
				return [];

			if (element.ValueKind != JsonValueKind.Object)
				throw new JsonException("Watcher trigger 'parameters' must be a JSON object of name/template pairs.");

			var result = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var property in element.EnumerateObject())
			{
				result[property.Name] = property.Value.ValueKind == JsonValueKind.String
					? property.Value.GetString() ?? string.Empty
					: property.Value.GetRawText();
			}

			return result;
		}

		private static WebhookResponseConfig ParseWebhookResponseConfig(JsonElement element)
		{
			return new WebhookResponseConfig
			{
				WaitForResult = element.TryGetProperty("waitForResult", out var wfr) && wfr.GetBoolean(),
				ResponseTemplate = element.TryGetProperty("responseTemplate", out var rt) ? rt.GetString() : null,
				TimeoutSeconds = element.TryGetProperty("timeoutSeconds", out var ts) ? ts.GetInt32() : 120,
			};
		}

		public override void Write(Utf8JsonWriter writer, TriggerConfig value, JsonSerializerOptions options)
		{
			JsonSerializer.Serialize(writer, value, value.GetType(), options);
		}
	}

	// ── YAML Support ──

	/// <summary>
	/// File extensions recognized as YAML orchestration files.
	/// </summary>
	private static readonly string[] s_yamlExtensions = [".yaml", ".yml"];

	/// <summary>
	/// The set of file extensions recognized as orchestration files (JSON and YAML).
	/// </summary>
	public static readonly string[] OrchestrationFileExtensions = [".json", ".yaml", ".yml"];

	/// <summary>
	/// Returns true if the file extension indicates a YAML file.
	/// </summary>
	public static bool IsYamlFile(string path)
	{
		var ext = Path.GetExtension(path);
		return s_yamlExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Reads an orchestration file and returns its content as a JSON string.
	/// YAML files (.yaml, .yml) are converted to JSON; JSON files are returned as-is.
	/// </summary>
	private static string ReadAsJson(string path)
	{
		var content = File.ReadAllText(path);
		return IsYamlFile(path) ? ConvertYamlToJson(content) : content;
	}

	private static string? GetBaseDirectory(string path, string? sourcePath)
	{
		var basePath = string.IsNullOrWhiteSpace(sourcePath) ? path : sourcePath;
		return Path.GetDirectoryName(Path.GetFullPath(basePath));
	}

	/// <summary>
	/// Converts a YAML string to a JSON string.
	/// Uses YamlDotNet's JSON-compatible serializer to ensure output is valid JSON
	/// that can be parsed by System.Text.Json.
	/// </summary>
	public static string ConvertYamlToJson(string yaml)
	{
		var deserializer = new DeserializerBuilder()
			.WithAttemptingUnquotedStringTypeDeserialization()
			.Build();
		var yamlObject = deserializer.Deserialize(new StringReader(yaml));

		if (yamlObject is null)
			throw new InvalidOperationException("YAML content is empty or null.");

		var serializer = new SerializerBuilder()
			.JsonCompatible()
			.Build();

		return serializer.Serialize(yamlObject);
	}

	/// <summary>
	/// Gets all orchestration files (JSON and YAML) from a directory.
	/// </summary>
	public static string[] GetOrchestrationFiles(string directory, SearchOption searchOption = SearchOption.TopDirectoryOnly)
	{
		return Directory.GetFiles(directory, "*.*", searchOption)
			.Where(f => OrchestrationFileExtensions.Any(ext =>
				f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
			.ToArray();
	}

	/// <summary>
	/// Pre-extracts the <c>variables</c> dictionary from the raw orchestration JSON.
	/// This allows <c>{{vars.*}}</c> expressions in file paths (e.g., <c>systemPromptFile</c>)
	/// to be resolved at parse time, before the full deserialization pass runs.
	/// Returns null when no variables are defined.
	/// </summary>
	private static IReadOnlyDictionary<string, string>? ExtractVariables(string json)
	{
		try
		{
			using var doc = JsonDocument.Parse(json);
			if (!doc.RootElement.TryGetProperty("variables", out var vars) || vars.ValueKind != JsonValueKind.Object)
				return null;

			var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var prop in vars.EnumerateObject())
			{
				if (prop.Value.ValueKind == JsonValueKind.String)
					dict[prop.Name] = prop.Value.GetString()!;
			}

			return dict.Count > 0 ? dict : null;
		}
		catch
		{
			// If we cannot pre-parse the JSON for variables, proceed without them.
			// The main deserialization pass will surface any real JSON errors.
			return null;
		}
	}
}
