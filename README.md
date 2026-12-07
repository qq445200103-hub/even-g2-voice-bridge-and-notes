# Even G2 Voice Bridge & Interaction Postmortem (P017 & P020)

> 对应备选清单编号：**24**（Even Voice Bridge 全局语音输入原型）+ **25**（Even G2 长按语音交互失败复盘）

## 简介 / Overview
1. **Even Voice Bridge (`apps/windows-voice-bridge`, `apps/even-hub-plugin`, `packages/protocol`)**：探索将智能眼镜手势事件经手机中继与受控 WebSocket 安全注入 Windows 当前焦点的系统级桥接原型（已完成真机手势 + 安全测试框联调；真实眼镜语音→ASR→Windows 完整闭环仍在探索中）。
2. **Even G2 长按交互失败复盘 (`docs/LONG_PRESS_POSTMORTEM.md`)**：以实测证据记录为何公开 SDK 与真机系统层无法支持长按对讲机模式，并给出单击 Toggle 替代架构。

## 脱敏说明
- 已剔除私有构建包 `out.ehpk`、打包缓存与本机路径。
