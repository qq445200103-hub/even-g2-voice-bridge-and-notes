# 手机—Windows WebSocket 协议

状态：协议 v1 已定义并有 TypeScript 参考校验/接收器测试；真实 WebSocket、Windows 输入层和 C# 编译验证尚未实现。

## 文件

- `schema/v1/envelope.schema.json`：协议 v1 的唯一规范源，使用 JSON Schema Draft 2020-12。
- `src/v1/types.ts`：TypeScript 判别联合、错误码和时间策略常量。
- `src/v1/validator.ts`：不可信 JSON 的运行时 Schema 校验。
- `src/v1/receiver.ts`：无系统输入副作用的 Windows 侧幂等参考接收器，只产出受限动作。
- `models/csharp/ProtocolV1Models.cs`：供 .NET 8 使用的 `System.Text.Json` 模型。
- `fixtures/v1/valid/`、`fixtures/v1/invalid/`：有效和无效消息样例。
- `test/`：Schema、认证、状态、副作用隔离、幂等、乱序、版本和重连测试。
- `CODEGEN.md`：TypeScript/C# 使用和同步规则。

完整语义见 [`docs/protocol-v1.md`](../../docs/protocol-v1.md)。

## 验证

```powershell
cd packages/protocol
npm install
npm run check
```

`npm run check` 先运行严格 TypeScript 类型检查，再执行 Node 测试。协议不定义任何原始音频消息，也不接受脚本、shell 字符串或任意键码字段。
