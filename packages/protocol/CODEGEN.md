# TypeScript 与 C# 使用说明

`schema/v1/envelope.schema.json` 是协议 v1 的唯一规范源。修改消息字段时必须先更新 Schema、fixtures 和测试，再同步语言模型。

## TypeScript

- `src/v1/types.ts` 提供判别联合 `EnvelopeV1`、各消息 payload、错误码和时间策略常量。
- `src/v1/validator.ts` 用 JSON Schema 对不可信 JSON 做运行时校验。
- `src/v1/receiver.ts` 是无 Windows 输入副作用的 Windows 侧参考接收器：它只返回建议动作，不调用输入注入、shell、`eval` 或键码 API，并拒绝方向错误的 `pair.accept`。

不要把 TypeScript 静态类型当作网络输入校验；收到 JSON 后必须先调用 `validateEnvelope`。

## C#

`models/csharp/ProtocolV1Models.cs` 提供可直接加入 .NET 8 项目的 `System.Text.Json` 模型。接收端流程必须是：

1. 用 Draft 2020-12 兼容校验器验证原始 JSON 与 `envelope.schema.json`；
2. 反序列化为 `EnvelopeV1`；
3. 按 `Type` 选择对应 payload record；
4. 应用 messageId、utteranceId、gestureId 和 sequence 策略；
5. 最后才把参考动作交给受保护的 Windows 输入层。

C# 模型没有重复实现 Schema 的长度、枚举和 `additionalProperties: false` 约束，避免两套模型逻辑漂移。Windows 工程的严格接收器和一致性测试位于 `apps/windows-voice-bridge/`；测试会对协议目录内全部有效/无效 fixtures 检查相同结论。

第 3 步已用 .NET SDK 8.0.424 编译 C# 模型和 Windows 接收器，并执行 fixtures 一致性测试。
