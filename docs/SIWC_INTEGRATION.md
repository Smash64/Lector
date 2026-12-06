# 在 LECTOR 中授权 ChatGPT

在 **设置 → 连接 ChatGPT** 选择 **使用 ChatGPT 继续**。LECTOR 会打开系统浏览器。请在 OpenAI 的页面选好账号和工作区，查看权限并确认使用 ChatGPT 套餐。授权完成后，LECTOR 会显示连接状态。账号资格与可用模型由 ChatGPT 返回。 [OpenAI 登录与注册说明](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)

连接后，点击发送会提交当前文字。置顶悬浮窗的 **解释** 可翻译并讲解词语、句法和长句结构。**拓展** 提供相关背景。它们优先使用输入框中选中的部分，随后使用草稿文字。AI 回复语言和翻译目标语言可在设置里单独调整。 [模型与推理](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)

框选截图会直接加入本地草稿。点击 **发送**、**解释** 或 **拓展** 时，所用的文字和图片会提交给 ChatGPT。同次运行中已发送的消息可作为后续上下文。关闭应用或切换账号会清空会话的发送上下文。流式请求使用 `store: false`。

图片输入取决于当前模型。会话可显示服务返回的图片附件。现有的 ChatGPT 套餐连接支持识图，图片生成工具需要单独接入。 [ChatGPT 套餐接口限制](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations#responses-api)

Windows 客户端使用官方动态注册、PKCE、`127.0.0.1` 回调和 OpenID Connect 验证。账号凭证由 Windows DPAPI 为当前账户加密保存。设置页可添加或切换账户、取消进行中的授权、断开连接，并打开 ChatGPT 用量设置管理远端权限。 [账号与会话](https://developers.openai.com/siwc/token-sharing-open-source/accounts-and-sessions)

本地测试验证了模拟授权回调、模型发现、流式回复和撤销。真实账号授权由用户在浏览器中完成。
