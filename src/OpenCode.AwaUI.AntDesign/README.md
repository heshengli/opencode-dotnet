# OpenCode.AwaUI.AntDesignesign

基于 [AwAUI CSS / Tailwind v4](https://awaui.com/docs/css-and-tailwind) 与 Ant Design 5 设计 Token 体系构建的声明式组件库，供 OpenCodeNet Desktop 及相关 AwAUI 应用复用。

## 设计原则

- **Token 驱动**：所有颜色/圆角/间距/字体/阴影通过 `--ant-*` CSS 自定义属性定义，深浅主题由 `[data-antd-theme="dark"]` 零销毁切换。
- **作用域样式**：每个组件配套 `X.awaui.css`（组件级作用域），零第三方依赖。
- **与 Fluent 共存**：组件库共享同一 AwAUI CSS 引擎，通过 `AntDesignTheme.SetDark(root, bool)` 与 `FluentTheme.SetVariant` 同步切换深浅色。

## 组件清单（17 个）

| 分类   | 组件                    | 主要属性                                                                               |
| ---- | --------------------- | ---------------------------------------------------------------------------------- |
| 通用   | `AntButton`           | `Label` `Type`(primary/default/dashed/text/link) `Size` `Block` `Danger` `OnClick` |
| 通用   | `AntTag`              | `Label` `Color`(default/blue/green/gold/red/purple/processing)                     |
| 布局   | `AntCard`             | `Title` `Extra` `Body` `Bordered` `Hoverable`                                      |
| 布局   | `AntDivider`          | `Text` `Dashed`                                                                    |
| 布局   | `AntSpace`            | `Direction` `Size` `Body`                                                          |
| 导航   | `AntBreadcrumb`       | `Items`                                                                            |
| 导航   | `AntTabs`             | `Tabs` `Active` `Content` `OnChange`                                               |
| 数据录入 | `AntInput`            | `Value` `Placeholder` `Size`                                                       |
| 数据录入 | `AntSwitch`           | `Checked` `Label`                                                                  |
| 数据展示 | `AntBadge`            | `Label` `Count` `Max` `Status`                                                     |
| 数据展示 | `AntAvatar`           | `Label` `Size` `Shape`                                                             |
| 数据展示 | `AntStatistic`        | `Title` `Value` `Suffix`                                                           |
| 数据展示 | `AntProgress`         | `Percent`                                                                          |
| 数据展示 | `AntListItem`         | `Title` `Description` `Actions`                                                    |
| 数据展示 | `AntDescriptionsItem` | `Label` `Content`                                                                  |
| 反馈   | `AntAlert`            | `Type`(info/success/warning/error) `Message` `Description`                         |
| 反馈   | `AntEmpty`            | `Description`                                                                      |

## 使用方式

1. 项目引用 `OpenCode.AwaUI.AntDesign`，并配置标签命名空间：
   ```xml
   <AwAUIMarkupNamespaces>你的组件命名空间;OpenCode.AwaUI.AntDesign.Components</AwAUIMarkupNamespaces>
   ```
2. 在 `.awaui` 中引入并使用：
   ```razor
   @using OpenCode.AwaUI.AntDesign.Components
   <AntButton Label="Primary" Type="primary" />
   <AntAlert Type="success" Message="成功" Description="操作已完成。" />
   ```
3. 主题切换：
   ```csharp
   AntDesignTheme.SetDark(host.Root, dark: true);
   ```

## 主题 Token

完整 Token 见 `Styles/antd-tokens.css`：

- 品牌色 `--ant-color-primary: #1677ff`
- 语义色 `--ant-color-success/warning/error/info`
- 文本 `--ant-color-text` / `-secondary` / `-tertiary` / `-quaternary`
- 表面 `--ant-color-bg-container` / `-elevated` / `-layout` / `-subtle`
- 边框 `--ant-color-border` / `-secondary` / `--ant-color-split`
- 圆角 `--ant-border-radius-xs/sm/base/lg/xl`
- 间距 `--ant-padding-xxs` … `--ant-padding-xl`
- 字体 `--ant-font-size*` / `--ant-font-weight-strong`
- 控件高度 `--ant-control-height*`
- 阴影 `--ant-box-shadow` / `--ant-box-shadow-secondary`

## 预览

在 OpenCodeNet Desktop 顶部栏点击 `AntD` 按钮，或在命令面板中搜索 `Ant Design` 打开组件画廊。
