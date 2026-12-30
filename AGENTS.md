# Cubebuilder Agent & Engineering Guidelines

## 核心工程原则（Core Principles）

1. **严格对齐上游语义（Upstream Parity by Default）**
   - 本项目的核心目标是在 C# / .NET 11（默认 Native AOT）生态中完整、忠实地对齐上游 Kubernetes Operator 工具链（参考仓库位于 `./ref/kubebuilder`、`./ref/controller-runtime`、`./ref/controller-tools` 以及 `k8s.io/apimachinery`）。
   - 凡涉及运行时行为、默认配置策略（如 TLS / 鉴权 / Leader Election / Informer / WorkQueue）、代码生成规则（CRD OpenAPI v3 / RBAC / Webhook / DeepCopy）、脚手架契约或错误语义，**默认直接对齐上游 Go 实现**，不得擅自简化或向用户追问“对齐上游还是降级简化”。

2. **零历史兼容包袱，直接彻底修复（Zero Backward-Compatibility Baggage）**
   - 本项目尚未正式发布，**没有任何外部存量用户**。
   - 发现 API 签名、可空性契约、数据结构、协议模型或模块分层缺陷时，**一律直接重构/修复到最干净、最正确的终态设计**；禁止为了“向后兼容”保留有缺陷的旧接口、冗余重载、兼容垫片（shims）或妥协式补丁。

## 架构与约束基线

- 项目以 .NET 11 为目标。Native AOT 构建须消除所有 `IL2xxx` 和 `IL3xxx` 告警，禁止压制告警。Kubernetes 公共类型和序列化契约统一放在 `KubeMachinery`。跨层调用只使用公开 API，禁止访问其他模块的私有状态。
- 模块依赖遵循下三角 FR–DP 矩阵。详细设计记录位于本机 `~/.agents/Cubebuilder/axiomatic-design.md`。其他环境可查阅 [贡献指南](CONTRIBUTING.md#match-upstream-behavior) 和各项目的 `ProjectReference`。
