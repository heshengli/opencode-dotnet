# OpenCodeNet.AwaUI.AntDesign

基于 [AwAUI CSS / Tailwind v4](https://awaui.com/docs/css-and-tailwind) 构建的声明式组件库，对齐 **Ant Design 6** 设计 Token 与 **Ant Design X 2.0** AI 对话组件，供 OpenCodeNet Desktop 及相关 AwAUI 应用复用。

## 设计原则

- **Token 驱动**：对齐 Ant Design 6 纯 CSS Variables 架构（Seed → Map → Alias 三层语义），所有颜色/圆角/间距/字体/阴影/动效通过 `--ant-*` 自定义属性定义；深浅主题由 `[data-antd-theme="dark"]` 零销毁切换。
- **作用域样式**：每个组件配套 `X.awaui.css`（组件级作用域），零第三方依赖。
- **与 Fluent 共存**：共享 AwAUI CSS 引擎，通过 `AntDesignTheme.SetDark(root, bool)` 与 `FluentTheme.SetVariant` 同步切换深浅色。

## Ant Design 6 基础组件（17 个）

| 分类 | 组件 | 主要属性 |
|---|---|---|
| 通用 | `AntButton` | `Label` `Type`(primary/default/dashed/text/link) `Size` `Block` `Danger` `OnClick` |
| 通用 | `AntTag` | `Label` `Color`(default/blue/green/gold/red/purple/processing) |
| 布局 | `AntCard` | `Title` `Extra` `Body` `Bordered` `Hoverable` |
| 布局 | `AntDivider` | `Text` `Dashed` |
| 布局 | `AntSpace` | `Direction` `Size` `Body` |
| 导航 | `AntBreadcrumb` | `Items` |
| 导航 | `AntTabs` | `Tabs` `Active` `Content` `OnChange` |
| 数据录入 | `AntInput` | `Value` `Placeholder` `Size` |
| 数据录入 | `AntSwitch` | `Checked` `Label` |
| 数据展示 | `AntBadge` | `Label` `Count` `Max` `Status` |
| 数据展示 | `AntAvatar` | `Label` `Size` `Shape` |
| 数据展示 | `AntStatistic` | `Title` `Value` `Suffix` |
| 数据展示 | `AntProgress` | `Percent` |
| 数据展示 | `AntListItem` | `Title` `Description` `Actions` |
| 数据展示 | `AntDescriptionsItem` | `Label` `Content` |
| 反馈 | `AntAlert` | `Type`(info/success/warning/error) `Message` `Description` |
| 反馈 | `AntEmpty` | `Description` |

## Ant Design X 2.0 AI 对话组件（14 个）

命名空间 `OpenCodeNet.AwaUI.AntDesign.Components.X`，对齐 [ant-design-x 组件总览](https://ant-design-x.antgroup.com/components/overview-cn) 的五大分类：

| 分类 | 组件 | 主要属性 |
|---|---|---|
| 通用 | `XBubble` | `Content` `Role`(user/assistant) `Variant`(filled/outlined/shadow) |
| 通用 | `XConversations` | `Title` `Items` `Active` `OnSelect` |
| 通用 | `XNotification` | `Title` `Description` `Type`(info/success/warning/error) |
| 唤醒 | `XWelcome` | `Title` `Description` |
| 唤醒 | `XPrompts` | `Title` `Items` `OnSelect` |
| 确认 | `XThink` | `Title` `Status` `Content` |
| 确认 | `XThoughtChain` | `Steps` |
| 表达 | `XAttachments` | `Files` |
| 表达 | `XSender` | `Value` `Placeholder` `Hint` `SubmitLabel` `OnSubmit` |
| 表达 | `XSuggestion` | `Title` `Items` `OnSelect` |
| 反馈 | `XActions` | `Items` `OnAction` |
| 反馈 | `XFileCard` | `Name` `Description` |
| 反馈 | `XSources` | `Title` `Items` |
| 反馈 | `XCodeHighlighter` | `Language` `Code` |

## 使用方式

1. 项目引用 `OpenCodeNet.AwaUI.AntDesign`，并配置标签命名空间：
   ```xml
   <AwAUIMarkupNamespaces>
     你的组件命名空间;OpenCodeNet.AwaUI.AntDesign.Components;OpenCodeNet.AwaUI.AntDesign.Components.X
   </AwAUIMarkupNamespaces>
   ```
2. 在 `.awaui` 中引入并使用：
   ```razor
   @using OpenCodeNet.AwaUI.AntDesign.Components
   @using OpenCodeNet.AwaUI.AntDesign.Components.X

   <AntButton Label="Primary" Type="primary" />
   <XBubble Role="assistant" Content="已分析完成。" />
   <XSender Placeholder="输入消息…" />
   ```
3. 主题切换：
   ```csharp
   AntDesignTheme.SetDark(host.Root, dark: true);
   ```

## 主题 Token（Ant Design 6）

完整 Token 见 `Styles/antd-tokens.css`：

- 品牌色 `--ant-color-primary: #1677ff`（深色 `#1668dc`）
- 语义色 `--ant-color-success/warning/error/info` 及 `Bg/Border/Text` 梯度
- 预设色板 `--ant-blue` / `--ant-purple` / `--ant-cyan` / `--ant-green` / `--ant-gold` 等
- 文本 `--ant-color-text` / `-secondary` / `-tertiary` / `-quaternary` / `-description` / `-placeholder`
- 表面 `--ant-color-bg-container` / `-elevated` / `-layout` / `-mask` / `-spotlight`
- 边框 `--ant-color-border` / `-secondary` / `--ant-color-split`
- 圆角 `--ant-border-radius-xs/sm/outer/base/lg/xl`
- 间距 `--ant-size-*` / `--ant-padding-*`
- 字体 `--ant-font-family` / `--ant-font-family-code` / `--ant-font-size*`
- 控件高度 `--ant-control-height*`
- 动效 `--ant-motion-duration-fast/mid/slow`
- 阴影 `--ant-box-shadow` / `-secondary` / `-tertiary`

## 预览

在 OpenCodeNet Desktop 顶部栏点击 `AntD` 按钮打开组件画廊，可在 `Ant Design 6` 与 `Ant Design X` 两个标签页间切换预览。
