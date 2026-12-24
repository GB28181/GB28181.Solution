# 说明

测试用到并且通过的的代码，不要删除或者屏蔽，直接留着

同一个功能/函数的测试代码直接copy成多份，用命名区分

## 公开接口安全冒烟

在隔离的本地测试服务上运行：

```bash
python3 Testing/Security/test_open_api_security.py
```

默认地址为 `http://127.0.0.1:18082`，可通过 `GB28181_TEST_BASE_URL`、`GB28181_TEST_ADMIN_USER`、`GB28181_TEST_ADMIN_PASSWORD` 指定测试环境。测试覆盖未登录 401、SIP/LLM/流媒体配置脱敏和空白密钥保留；不要连接生产环境。