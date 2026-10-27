using System.Net;
using System.Text;
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Bluetooth;
using DarkHoney.PhoneMcpBridge.Security;
using DarkHoney.PhoneMcpBridge.Telephony;
using DarkHoney.PhoneMcpBridge.Audio;
using DarkHoney.PhoneMcpBridge.Voice;
using DarkHoney.PhoneMcpBridge.DirectHfp;

namespace DarkHoney.PhoneMcpBridge.Http;

internal sealed partial class McpHttpServer : IDisposable
{
    private const string SupportedProtocolVersion = "2024-11-05";
    private static readonly string[] ModernProtocolVersions =
    [
        "2026-07-28",
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        SupportedProtocolVersion
    ];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly BridgeSettings _settings;
    private readonly string _token;
    private readonly BluetoothPairingService _pairing;
    private readonly ActionConfirmationStore _confirmations = new();
    private readonly WindowsTelephonyService _telephony = new();
    private readonly IPhoneCallAudio _callAudio = new UnavailablePhoneCallAudio();
    private readonly ScoDriverDiagnostics _scoDriverDiagnostics = new();
    private readonly PhoneConversationCoordinator _conversation;
    private readonly DirectHfpProbe _hfpProbe = new();
    private readonly HttpListener _listener = new();
    private CancellationTokenSource? _shutdown;
    private Task? _acceptLoop;
    private int _disposed;

    public McpHttpServer(BridgeSettings settings, string token, BluetoothPairingService pairing)
    {
        _settings = settings;
        _token = token;
        _pairing = pairing;
        _conversation = new(_callAudio, (operationId, transportKey) =>
            (_telephony.GetOperationStatus(operationId) is { State: "connected" } call && call.TransportKey == transportKey) ||
            (_directHfp.GetSnapshot() is { Connected: true, ServiceLevelConnected: true, CallState: "connected" } direct &&
                direct.CurrentOperationId == operationId && direct.ConnectionKey == transportKey));
        _listener.Prefixes.Add($"http://127.0.0.1:{settings.Port}/");
    }

    public string Endpoint => _settings.Endpoint;

    public bool IsRunning => _listener.IsListening;

    public void Start()
    {
        if (_shutdown is not null)
        {
            return;
        }

        _shutdown = new CancellationTokenSource();
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_shutdown.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown?.Cancel();
        _listener.Stop();
        _listener.Close();
        try
        {
            _acceptLoop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Shutdown races are expected when HttpListener is stopped during GetContextAsync.
        }
        _shutdown?.Dispose();
        _shutdown = null;
        try
        {
            Task.Run(async () =>
            {
                await _conversation.DisposeAsync();
                await _directHfp.DisposeAsync();
                _telephony.Dispose();
            }).Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException) { }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(context, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            if (context.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/health")
            {
                await WriteJsonAsync(context.Response, new
                {
                    ok = true,
                    service = "darkhoney-phone-mcp",
                    mcpEndpoint = Endpoint,
                    running = IsRunning
                }, HttpStatusCode.OK, cancellationToken);
                return;
            }

            if (path != "/mcp")
            {
                await WriteJsonAsync(context.Response, new { error = "not_found" }, HttpStatusCode.NotFound, cancellationToken);
                return;
            }

            if (!IsAuthorized(context.Request))
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                await WriteJsonAsync(context.Response, new { error = "unauthorized" }, HttpStatusCode.Unauthorized, cancellationToken);
                return;
            }

            context.Response.Headers["MCP-Protocol-Version"] = SupportedProtocolVersion;

            if (!context.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers["Allow"] = "POST";
                await WriteJsonAsync(context.Response, new { error = "method_not_allowed" }, HttpStatusCode.MethodNotAllowed, cancellationToken);
                return;
            }

            if (context.Request.ContentLength64 is > 1024 * 1024)
            {
                await WriteJsonAsync(context.Response, new { error = "request_too_large" }, HttpStatusCode.RequestEntityTooLarge, cancellationToken);
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var response = await HandleJsonRpcAsync(document.RootElement, cancellationToken);
            if (response is null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Accepted;
                context.Response.Close();
                return;
            }

            await WriteJsonAsync(context.Response, response, HttpStatusCode.OK, cancellationToken);
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context.Response, JsonRpcError(null, -32700, "Parse error"), HttpStatusCode.BadRequest, CancellationToken.None);
        }
        catch (Exception)
        {
            await WriteJsonAsync(context.Response, new
            {
                error = "internal_error",
                message = "桥接服务内部错误；未向 MCP 客户端返回异常详情。"
            }, HttpStatusCode.InternalServerError, CancellationToken.None);
        }
        finally
        {
            context.Response.Close();
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        var authorization = request.Headers["Authorization"];
        if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
        {
            return CryptographicEquals(authorization[7..].Trim(), _token);
        }

        return CryptographicEquals(request.Headers["X-MCP-Token"]?.Trim() ?? string.Empty, _token);
    }

    private static bool CryptographicEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private async Task<object?> HandleJsonRpcAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("method", out var methodElement))
        {
            return JsonRpcError(null, -32600, "Invalid Request");
        }

        var method = methodElement.GetString();
        request.TryGetProperty("id", out var id);
        var hasId = id.ValueKind != JsonValueKind.Undefined;
        request.TryGetProperty("params", out var parameters);

        switch (method)
        {
            case "notifications/initialized":
            case "notifications/cancelled":
            case "ping":
                return hasId ? JsonRpcResult(id, new { }) : null;

            case "initialize":
                var requestedVersion = parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("protocolVersion", out var protocolVersionElement) &&
                    protocolVersionElement.ValueKind == JsonValueKind.String
                    ? protocolVersionElement.GetString()
                    : null;
                return JsonRpcResult(id, new
                {
                    protocolVersion = ModernProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
                        ? requestedVersion
                        : SupportedProtocolVersion,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "darkhoney-phone-mcp", version = "0.1.0" }
                });

            case "server/discover":
                return JsonRpcResult(id, new
                {
                    supportedVersions = ModernProtocolVersions,
                    capabilities = new { tools = new { listChanged = false } },
                    ttlMs = 0,
                    cacheScope = "private",
                    resultType = "complete",
                    _meta = new Dictionary<string, object?>
                    {
                        ["io.modelcontextprotocol/serverInfo"] = new
                        {
                            name = "darkhoney-phone-mcp",
                            version = "0.1.0"
                        }
                    }
                });

            case "tools/list":
                return JsonRpcResult(id, new { tools = ToolCatalog() });

            case "tools/call":
                return await HandleToolCallAsync(id, parameters, cancellationToken);

            default:
                return JsonRpcError(id, -32601, $"Method not found: {method}");
        }
    }

    private async Task<object> HandleToolCallAsync(JsonElement id, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("name", out var nameElement))
        {
            return JsonRpcError(id, -32602, "tools/call requires params.name");
        }

        var name = nameElement.GetString();
        parameters.TryGetProperty("arguments", out var arguments);
        arguments = arguments.ValueKind == JsonValueKind.Undefined ? default : arguments;

        switch (name)
        {
            case "phone_status":
                return JsonRpcResult(id, ToolResult(ToPublicPhoneStatus(await _pairing.GetPhoneStatusAsync(cancellationToken))));
            case "bluetooth_devices":
                return JsonRpcResult(id, ToolResult(new
                {
                    devices = (await _pairing.ListDevicesAsync(cancellationToken)).Select(ToPublicDevice).ToArray()
                }));
            case "map_diagnostics":
                return JsonRpcResult(id, ToolResult(ToPublicMapProbe(await _pairing.ProbeMapAsync(cancellationToken))));
            case "list_recent_messages":
                return await HandleRecentMessagesAsync(id, arguments, cancellationToken);
            case "prepare_sms":
            case "send_sms":
                return await HandleSmsAsync(id, name, arguments, cancellationToken);
            case "sms_status":
                return JsonRpcResult(id, ToolResult(await _pairing.VerifySentAsync(RequiredString(arguments, "messageHandle"), cancellationToken)));
            case "telephony_status":
                return JsonRpcResult(id, ToolResult(await _telephony.GetStatusAsync(cancellationToken)));
            case "telephony_capability_diagnostics":
                return JsonRpcResult(id, ToolResult(new PhoneCapabilityDiagnostics().Probe()));
            case "hfp_diagnostics":
                return JsonRpcResult(id, ToolResult(await _hfpProbe.ProbeAsync("iPhone", cancellationToken)));
            case "audio_route_diagnostics":
                return await HandleAudioRouteDiagnosticsAsync(id, arguments, cancellationToken);
            case "sco_driver_diagnostics":
                return await HandleScoDriverDiagnosticsAsync(id, cancellationToken);
            case "voice_status":
                return JsonRpcResult(id, ToolResult(new
                {
                    conversation = _conversation.GetStatus(),
                    realtimeApiKeyConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")),
                    realtimeModelConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DARKHONEY_REALTIME_MODEL")),
                    phoneLinkDependency = false,
                    defaultMicrophoneFallback = false
                }));
            case "stop_ai_conversation":
                return JsonRpcResult(id, ToolResult(await _conversation.StopAsync(cancellationToken)));
            case "prepare_ai_conversation":
            case "start_ai_conversation":
                return await HandleVoiceAsync(id, name, arguments, cancellationToken);
            case "connect_phone":
            case "hfp_connect":
            case "hfp_status":
            case "prepare_call":
            case "dial_number":
            case "call_status":
            case "prepare_hangup":
            case "hangup_call":
            case "prepare_answer":
            case "answer_call":
                return await HandleDirectHfpAsync(id, name, arguments, cancellationToken);
            case "read_verification_code":
            case "prepare_verification_code_read":
                return await HandleVerificationCodeAsync(id, name, arguments, cancellationToken);
            default:
                return JsonRpcError(id, -32602, $"Unknown tool: {name}");
        }
    }

    private async Task<object> HandleTelephonyAsync(JsonElement id, string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            if (name is "call_status" or "prepare_hangup" or "hangup_call")
            {
                var operationId = RequiredString(arguments, "operationId");
                var call = _telephony.GetOperationStatus(operationId);
                if (call is null) throw new ArgumentException("Unknown tracked call operation.");
                if (name == "call_status") return JsonRpcResult(id, ToolResult(call));
                if (name == "prepare_hangup") return JsonRpcResult(id, ToolResult(new
                {
                    state = "prepared", operationId,
                    confirmationToken = _confirmations.Prepare("hangup_call", operationId, string.Empty), expiresInSeconds = 300
                }));
                var end = await _confirmations.ExecuteAsync(RequiredString(arguments, "confirmationToken"), "hangup_call", operationId, string.Empty,
                    async () => (object?)await _telephony.EndCallAsync(operationId, cancellationToken) ?? new { state = "unknown" });
                return JsonRpcResult(id, ToolResult(end, end is not TelephonyCallResult { Error: null } ||
                    end is TelephonyCallResult { State: "unknown" or "failed" }));
            }

            var transportKey = RequiredString(arguments, "transportKey");
            var status = await _telephony.GetStatusAsync(cancellationToken);
            var matching = status.Transports.Where(transport => transport.TransportKey == transportKey &&
                transport.Name.Equals("iPhone", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length != 1) throw new ArgumentException("transportKey must identify exactly one paired iPhone transport.");
            if (name == "connect_phone")
                return JsonRpcResult(id, ToolResult(await _telephony.PrepareTransportAsync(transportKey, cancellationToken)));
            var recipient = RequiredString(arguments, "recipient");
            ValidateRecipient(recipient);
            if (name == "prepare_call") return JsonRpcResult(id, ToolResult(new
            {
                state = "prepared", recipient, transportKey,
                confirmationToken = _confirmations.Prepare("dial_number", recipient, transportKey), expiresInSeconds = 300,
                message = "客户端取得用户对目标手机及号码的拨号授权后调用 dial_number。"
            }));
            var token = RequiredString(arguments, "confirmationToken");
            var result = await _confirmations.ExecuteAsync(token, "dial_number", recipient, transportKey,
                async () => await _telephony.DialAsync(transportKey, recipient, token, cancellationToken));
            return JsonRpcResult(id, ToolResult(result, result is not TelephonyCallResult { RequestSubmitted: true, Error: null } ||
                result is TelephonyCallResult { State: "unknown" or "failed" }));
        }
        catch (ArgumentException ex) { return JsonRpcError(id, -32602, ex.Message); }
    }

    private async Task<object> HandleSmsAsync(JsonElement id, string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            var recipient = RequiredString(arguments, "recipient");
            var body = RequiredString(arguments, "body");
            ValidateRecipient(recipient);
            if (string.IsNullOrWhiteSpace(body) || body.Length > 480 || body.Contains('\0'))
                throw new ArgumentException("body must contain 1-480 characters without NUL.");
            if (name == "prepare_sms")
            {
                var targetKey = await _pairing.GetSmsPhoneKeyAsync(cancellationToken);
                if (targetKey is null) throw new ArgumentException("No unique connected iPhone MAP target.");
                return JsonRpcResult(id, ToolResult(new
                {
                    state = "prepared", recipient, body, phoneKey = targetKey,
                    confirmationToken = _confirmations.Prepare("send_sms", recipient, targetKey + "\0" + body),
                    expiresInSeconds = 300,
                    message = "仅生成预览；客户端须取得用户对收件人和正文的授权后再调用 send_sms。"
                }));
            }
            var token = RequiredString(arguments, "confirmationToken");
            var phoneKey = RequiredString(arguments, "phoneKey");
            var result = await _confirmations.ExecuteAsync(token, "send_sms", recipient, phoneKey + "\0" + body,
                async () => await _pairing.SendSmsAsync(recipient, body, phoneKey, cancellationToken));
            return JsonRpcResult(id, ToolResult(result, result is not MapSendResult { Accepted: true }));
        }
        catch (ArgumentException ex) { return JsonRpcError(id, -32602, ex.Message); }
    }

    private static string RequiredString(JsonElement arguments, string property)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"Missing string argument: {property}");
        return value.GetString()!;
    }

    private static void ValidateRecipient(string recipient)
    {
        var digits = recipient.StartsWith('+') ? recipient[1..] : recipient;
        if (digits.Length is < 3 or > 15 || !digits.All(char.IsAsciiDigit))
            throw new ArgumentException("recipient must be a phone number containing digits and an optional leading +.");
    }

    private async Task<object> HandleRecentMessagesAsync(
        JsonElement id,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var limit = 10;
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("limit", out var limitElement) &&
            limitElement.ValueKind == JsonValueKind.Number &&
            limitElement.TryGetInt32(out var parsedLimit))
        {
            limit = Math.Clamp(parsedLimit, 1, 50);
        }

        var result = await _pairing.ReadRecentMessagesAsync(limit, cancellationToken);
        return JsonRpcResult(id, ToolResult(new
        {
            result.Succeeded,
            result.ServiceName,
            result.ServiceUuid,
            result.Messages,
            result.BodyAvailable,
            result.Message,
            result.Error,
            readOnly = true,
            bodySuppressed = true
        }, isError: !result.Succeeded));
    }

    private static object[] ToolCatalog() =>
    [
        new
        {
            name = "phone_status",
            description = "读取 IPhone 的 Windows 配对、连接状态以及当前 RFCOMM SDP 可见的 HFP、MAP、PBAP 服务。只读诊断，不执行电话或短信动作。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "bluetooth_devices",
            description = "列出 Windows 当前可见的蓝牙设备及配对状态。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "map_diagnostics",
            description = "只读建立 IPhone 的 MAP OBEX 会话并读取根文件夹列表，验证短信服务是否可用；不读取正文、不修改已读状态、不发送短信。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "list_recent_messages",
            description = "只读读取 IPhone MAP 收件箱的短信元数据，返回脱敏发件人后缀、时间、类型和已读状态；不返回短信正文或验证码。",
            inputSchema = new { type = "object", properties = new { limit = new { type = "integer", minimum = 1, maximum = 50 } }, additionalProperties = false }
        },
        new
        {
            name = "read_verification_code",
            description = "在用户当前会话明确取码请求后，消费 prepare_verification_code_read 对指定手机/短信的60秒一次性授权，读取并提取唯一验证码。只返回验证码、脱敏来源和原始消息时间；不缓存结果、不返回正文、不自动填写或转发。手机兼容性尚待实机验证。",
            inputSchema = new { type = "object", required = new[] { "messageHandle", "phoneKey", "metadataFingerprint", "confirmationToken" }, properties = new { messageHandle = new { type = "string", pattern = "^[0-9A-Fa-f]{16}$" }, phoneKey = new { type = "string", pattern = "^[0-9A-Fa-f]{64}$" }, metadataFingerprint = new { type = "string", pattern = "^[0-9A-Fa-f]{64}$" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "prepare_verification_code_read",
            description = "为最近收件箱中指定16位handle的短信生成60秒取码预览，绑定当前唯一iPhone与元数据；此步只读元数据。用户明确要求取码后才执行read_verification_code；不能仅因收到短信就自动读取。",
            inputSchema = new { type = "object", required = new[] { "messageHandle" }, properties = new { messageHandle = new { type = "string", pattern = "^[0-9A-Fa-f]{16}$" } }, additionalProperties = false }
        },
        new
        {
            name = "prepare_sms",
            description = "生成绑定号码和完整正文的五分钟短信预览令牌；不发送。执行前客户端必须取得用户授权。",
            inputSchema = new { type = "object", required = new[] { "recipient", "body" }, properties = new { recipient = new { type = "string" }, body = new { type = "string", maxLength = 480 } }, additionalProperties = false }
        },
        new
        {
            name = "send_sms",
            description = "使用 prepare_sms 绑定的令牌向唯一已连接 iPhone 提交短信一次；重复令牌回读原结果，未知结果禁止重新准备并重发。返回手机接受/已发送回读，不保证收件方送达。",
            inputSchema = new { type = "object", required = new[] { "recipient", "body", "phoneKey", "confirmationToken" }, properties = new { recipient = new { type = "string" }, body = new { type = "string" }, phoneKey = new { type = "string" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "sms_status",
            description = "报告发送回读限制；尚未验证手机支持跨连接持久消息句柄，无法凭旧句柄独立确认送达。不会发送或重发。",
            inputSchema = new { type = "object", required = new[] { "messageHandle" }, properties = new { messageHandle = new { type = "string", maxLength = 16 } }, additionalProperties = false }
        },
        new
        {
            name = "answer_call",
            description = "使用 prepare_answer 绑定的来电操作与确认令牌，由本应用直接发送接听指令一次；不表示双向音频已接通。",
            inputSchema = new { type = "object", required = new[] { "operationId", "transportKey", "confirmationToken" }, properties = new { operationId = new { type = "string" }, transportKey = new { type = "string" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "prepare_answer", description = "为唯一当前来电生成五分钟确认预览；不接听。",
            inputSchema = new { type = "object", required = new[] { "operationId", "transportKey" }, properties = new { operationId = new { type = "string" }, transportKey = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "hfp_diagnostics", description = "只读重新查询唯一 iPhone 的真实免提服务及 RFCOMM 通道；不连接控制通道、不拨号、不获取音频。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "voice_status", description = "读取自有 AI 电话流程、双向音频和 Realtime 配置状态；不连接 OpenAI、不采集音频、不操作手机连接程序。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "audio_route_diagnostics", description = "只读检查已连接的同一 iPhone 是否出现电话音频输入输出候选端点；只返回脱敏计数，不录音播放，不把候选视为双向音频已验证。可在来电或通话期间重复检查。",
            inputSchema = new { type = "object", required = new[] { "transportKey" }, properties = new { transportKey = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "sco_driver_diagnostics", description = "只读查询本应用私有 SCO 驱动是否已安装及其能力和状态；只打开唯一自有接口，不绑定手机、不建立音频连接。驱动存在或声称支持音频均不代表双向通话音频已验证。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
            annotations = new { readOnlyHint = true, destructiveHint = false, openWorldHint = false }
        },
        new
        {
            name = "prepare_ai_conversation", description = "为同一已接通电话的双向音频与Realtime会话生成授权预览；音频未验证则拒绝，不上传音频。",
            inputSchema = new { type = "object", required = new[] { "operationId", "transportKey" }, properties = new { operationId = new { type = "string" }, transportKey = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "start_ai_conversation", description = "用确认令牌将同一已接通电话的已验证双向音频接到Realtime；模型和密钥仅从本机环境配置读取。默认音频后端未就绪时明确拒绝。",
            inputSchema = new { type = "object", required = new[] { "operationId", "transportKey", "confirmationToken" }, properties = new { operationId = new { type = "string" }, transportKey = new { type = "string" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "stop_ai_conversation", description = "停止本应用的 Realtime 音频会话；不挂断手机电话。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "telephony_status", description = "只读检查 Windows 蓝牙电话线路、访问权限和本服务跟踪的通话状态。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "telephony_capability_diagnostics", description = "只读回读本进程包身份、应用ID、线程上下文与Windows电话能力CheckAccess结果；不请求权限、不注册或连接电话、不启动手机连接。Allowed不代表已有双向电话音轨。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
            annotations = new { readOnlyHint = true, destructiveHint = false, openWorldHint = false }
        },
        new
        {
            name = "connect_phone", description = "本应用直接连接唯一 iPhone 的 HFP 免提控制通道并完成握手；不拨号，不使用手机连接程序。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "hfp_connect", description = "本应用直接连接唯一 iPhone 的真实免提控制通道并完成协议握手；不使用手机连接程序、不拨号、不打开音频。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "hfp_status", description = "只读取得本应用直接免提控制通道状态和电话指示器；不拨号或接听。",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "prepare_call", description = "生成绑定 iPhone 传输和拨号号码的五分钟预览令牌；不拨号。",
            inputSchema = new { type = "object", required = new[] { "transportKey", "recipient" }, properties = new { transportKey = new { type = "string" }, recipient = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "dial_number", description = "使用用户已授权的 prepare_call 令牌拨号一次；重复令牌返回原结果，未知结果不可重拨。",
            inputSchema = new { type = "object", required = new[] { "transportKey", "recipient", "confirmationToken" }, properties = new { transportKey = new { type = "string" }, recipient = new { type = "string" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "call_status", description = "只读回读本服务发起的指定通话状态；不会拨号或挂断。",
            inputSchema = new { type = "object", required = new[] { "operationId" }, properties = new { operationId = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "prepare_hangup", description = "为本服务跟踪的指定通话生成挂断预览令牌；不挂断。",
            inputSchema = new { type = "object", required = new[] { "operationId" }, properties = new { operationId = new { type = "string" } }, additionalProperties = false }
        },
        new
        {
            name = "hangup_call", description = "取得用户授权后挂断本服务跟踪的指定通话，需 prepare_hangup 令牌。",
            inputSchema = new { type = "object", required = new[] { "operationId", "confirmationToken" }, properties = new { operationId = new { type = "string" }, confirmationToken = new { type = "string" } }, additionalProperties = false }
        }
    ];

    private static object NotReadyToolResult(string tool) => ToolResult(new
    {
        code = "not_ready",
        tool,
        message = "此工具已登记但尚未接入 iPhone 的 HFP/MAP/通知后端，未执行任何手机操作。"
    }, isError: true);

    private static object ToPublicPhoneStatus(BluetoothPhoneStatus status)
    {
        var candidates = status.PhoneCandidates;
        return new
        {
            status.CheckedAtUtc,
            status.Backend,
            status.Paired,
            status.Connected,
            serviceProfiles = new
            {
                HFP = HasProfile(candidates, "HFP"),
                MAP = HasProfile(candidates, "MAP"),
                PBAP = HasProfile(candidates, "PBAP")
            },
            devices = status.Devices.Select(ToPublicDevice).ToArray(),
            phoneCandidates = candidates.Select(ToPublicDevice).ToArray(),
            status.Message
        };
    }

    private static object ToPublicMapProbe(MapProbeResult result) => new
    {
        result.Succeeded,
        result.ServiceName,
        result.ServiceUuid,
        result.MaxPacketSize,
        connectionEstablished = result.Succeeded,
        rootFolders = result.Folders,
        result.Message,
        result.Error,
        readOnly = true
    };

    private static object ToPublicDevice(BluetoothDeviceInfo device) => new
    {
        device.Name,
        addressSuffix = MaskAddress(device.Address),
        device.IsPaired,
        device.IsConnected,
        services = device.Services.Select(static service => new
        {
            service.Profile,
            service.Name,
            service.Uuid,
            service.IsConnected,
            service.IsPaired
        }).ToArray(),
        serviceDiscoveryOk = string.IsNullOrWhiteSpace(device.ServiceDiscoveryError)
    };

    private static bool HasProfile(IEnumerable<BluetoothDeviceInfo> devices, string profile) =>
        devices.SelectMany(static device => device.Services)
            .Any(service => string.Equals(service.Profile, profile, StringComparison.OrdinalIgnoreCase));

    private static string? MaskAddress(string address) =>
        string.IsNullOrWhiteSpace(address)
            ? null
            : address.Length <= 4 ? address : $"…{address[^4..]}";

    private static object ToolResult(object payload, bool isError = false) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, JsonOptions) } },
        isError
    };

    private static object JsonRpcResult(JsonElement id, object result) => new
    {
        jsonrpc = "2.0",
        id,
        result
    };

    private static object JsonRpcError(JsonElement? id, int code, string message) => new
    {
        jsonrpc = "2.0",
        id,
        error = new { code, message }
    };

    private static async Task WriteJsonAsync(HttpListenerResponse response, object body, HttpStatusCode status, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        response.StatusCode = (int)status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
    }
}
