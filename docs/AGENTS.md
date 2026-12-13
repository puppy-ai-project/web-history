# Codex 项目开发指令

每次开始任务必须读取 `TECHNICAL_DESIGN.md` 和 `.agents/skills/history-manager/SKILL.md`。后者是本仓库强制开发规范，即使工具未自动加载 Skill 也必须主动读取并遵守。

- 按技术方案 P0–P5 推进，核心 PoC 未通过不得跳过阻断条件。
- 所有应用窗口自绘；Windows/macOS 是同等优先级目标，不允许先写死单平台再补另一平台。
- 不擅自增加本地历史数据库、服务器、云端业务表或更换框架。
- 每次提交前执行适用测试，最终报告修改文件、测试命令、结果、Windows/macOS 验收状态、阻塞及下一步。
- 用户明确修改规格时同步更新技术文档和 Skill；有冲突先询问，不静默改变架构。
- 发布流程与证书隔离遵守仓库根目录 `AGENTS.md` 和 `.agents/skills/release-package/SKILL.md`；未经用户授权不得推送、打标签或触发正式发布。
