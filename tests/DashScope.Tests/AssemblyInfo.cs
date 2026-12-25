// Copyright (c) Alibaba, Inc. and its affiliates.
using Xunit;

// 测试串行执行：回环端口、环境变量与 WebSocket 握手断言都依赖单连接/单实例。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
