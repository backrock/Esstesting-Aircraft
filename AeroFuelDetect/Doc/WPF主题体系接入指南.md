# WPF 主题体系接入指南

面向 WPF 开发。整条链路三件事：**向美工要什么** → **怎么转成 XAML** → **怎么装进自己的工程**。

对应的三块代码在仓库 `Tools` 下：

| 位置 | 作用 |
|---|---|
| `Tools\figma2xaml\` | 设计包 → XAML 令牌字典的转换器 |
| `Tools\Themes\` | 主题控件库，纯 XAML，输出 `AeroFuelDetect.Themes.dll` |
| `Tools\ThemeDemo\` | 全部控件的演示工程，用来验证与出图比对 |

---

## 第一部分：跟美工要怎么交付

### 1.1 交付物就三样

让美工打包成一个 zip，目录结构固定：

```
design.zip
  tokens/
    light.json          浅色 token
    dark.json           深色 token
  icons/
    icon-search.svg
    icon-close.svg
    ...
```

`tokens` 这一层可以省，两个 json 直接放包根也能识别；但**文件名必须是 `light.json` / `dark.json`**，不能叫 `Light Mode.json` 之类。

### 1.2 token 怎么写

Figma 侧用 Figma Variables 或 Tokens Studio 导出，叶子节点按 DTCG 写法：

```json
{
  "color": { "bg": { "window": { "$value": "#FFFFFF", "$type": "color" } } },
  "size":  { "button": { "height": { "$value": 32, "$type": "dimension" } } }
}
```

只认这几种 `$type`，其余一律转换失败并报出路径：

| `$type` | 用途 | 生成的资源 |
|---|---|---|
| `color` | 颜色 | `Xxx.Color` + `Xxx.Brush` |
| `dimension` / `size` / `number` / `double` | 尺寸、字号、线宽 | `Xxx.Size` |
| `spacing` / `space` / `thickness` | 间距、内边距 | `Xxx.Thickness` |
| `radius` | 圆角 | `Xxx.CornerRadius` |
| `fontFamily` | 字体名 | `Font.Xxx.Family` |
| `fontWeight` | 字重 | `Font.Xxx.Weight` |

不要给：渐变、阴影、模糊、混合模式。这些在 WPF 里是 `Effect` / `Brush` 组合，样式里手写更省事（阴影已在主题库里内联写好）。

### 1.3 命名规矩，这条最重要

Figma 里的变量名用**斜杠分层**，转换器按层做 PascalCase 拼接：

| Figma 变量名 | 生成的 WPF 资源键 |
|---|---|
| `color/bg/window` | `Window.Background.Color` / `Window.Background.Brush` |
| `color/text/primary` | `Primary.Text.Color` / `Primary.Text.Brush` |
| `color/line/divider` | `Divider.Line.Color` / `Divider.Line.Brush` |
| `color/accent/primary` | `Primary.Accent.Color` / `Primary.Accent.Brush` |
| `color/state/error` | `Error.State.Color` / `Error.State.Brush` |
| `size/button/height` | `Button.Height.Size` |
| `radius/card` | `Card.CornerRadius` |
| `space/2` | `Space.2.Thickness` |
| `font/size/body` | `Font.Body.Size` |
| `font/family/ui` | `Font.Ui.Family` |

规律：**颜色类三段会反转**（`属性/对象` 变成 `对象.属性`，比如 `bg/window` → `Window.Background`），尺寸、圆角、间距、字体不反转。跟美工讲清楚"颜色写 `color/属性/对象`"，两边就不会对不上。

变量层级控制在三段以内，超过三段拼出来的键会很长且难读。

### 1.4 两套 token 键必须完全一致

`light.json` 和 `dark.json` 的键必须一一对应，多一个少一个都会直接失败：

```
两套 token 的键不一致：
  深色缺少: Primary.Accent, Divider.Line
```

这是有意设计的：缺键意味着切主题时某个控件没有值，会在界面上表现为"局部不变色"，比报错难查得多。让美工两套一起维护，不要先做浅色再补深色。

### 1.5 图标要求

- 只要 **SVG**，不要 PNG（位图在高 DPI 下糊）。
- 必须是**纯路径**：能转成一条或几条 `Path` 数据。文字（text）、位图嵌入、滤镜、`<style>` 标签一律不行。
- 每个文件一个图标，画布尽量正方形，转换器取 SVG 的宽度作为 `Size`。
- 文件命名 `icon-xxx.svg` 或 `xxx.svg`，名字会变成资源键：`icon-search.svg` → `Icon.Search.Geometry` + `Icon.Search.Size`。
- 描边图标请在导出前**转成轮廓**（Figma：Outline stroke），转换器只认 `d` 路径，不处理 `stroke-width`。

### 1.6 交付前自检清单（发给美工）

- [ ] zip 里有 `tokens/light.json`、`tokens/dark.json`
- [ ] 两份 json 的键完全一致
- [ ] 只用了 color / dimension / spacing / radius / fontFamily / fontWeight
- [ ] 颜色变量按 `color/属性/对象` 命名
- [ ] 图标全部是 SVG，已 outline stroke，文件名用 `icon-` 前缀
- [ ] 没有渐变、阴影、位图

---

## 第二部分：转成 XAML

### 2.1 一条命令

在仓库根执行：

```
powershell -ExecutionPolicy Bypass -File Tools\build-figma2xaml.ps1 -In D:\design.zip -Out Tools\Themes\Tokens
```

脚本做两件事：先对 `src\*.mjs` 逐个 `node --check` 语法自检，再调用转换。不带参数时跑内置样例 `fixtures\sample`，输出到 `Tools\Themes\Tokens`。

不想用脚本也可以直接调 CLI：

```
cd Tools\figma2xaml
node src\cli.mjs --in ..\..\design.zip --out ..\Themes\Tokens
node src\cli.mjs --help
```

不需要 `npm install`，零第三方依赖；zip 解压走系统自带 `tar`。

### 2.2 输出三个文件

| 文件 | 内容 |
|---|---|
| `Tokens.Light.xaml` | 浅色令牌字典 |
| `Tokens.Dark.xaml` | 深色令牌字典（键与浅色一一对应） |
| `Icons.xaml` | 图标几何：`Icon.Search.Geometry`（Path 数据）+ `Icon.Search.Size` |

这三个文件是**生成物**，不要手改——下次转换会被覆盖。要改值就改美工那边的 Figma 变量，重转一次。

### 2.3 在 XAML 里怎么用

```xml
<!-- 颜色 -->
<Border Background="{DynamicResource Card.Background.Brush}"
        BorderBrush="{DynamicResource Divider.Line.Brush}" />

<!-- 尺寸、间距、圆角 -->
<Button Height="{DynamicResource Button.Height.Size}"
        Padding="{DynamicResource Space.2.Thickness}" />

<!-- 图标：几何 + 尺寸配一对。生成的几何是描边路径，用 Stroke 描边，
     不用 Fill（Fill 会把描边路径填成实心块） -->
<Path Data="{DynamicResource Icon.Search.Geometry}"
      Width="{DynamicResource Icon.Search.Size}"
      Height="{DynamicResource Icon.Search.Size}"
      Stroke="{DynamicResource Gray.Text.Brush}"
      StrokeThickness="1.6"
      Stretch="Uniform" />
```

**一律用 `DynamicResource`**。写 `StaticResource` 的话，值在窗口解析时就被固化，切主题时这一处不会变，表现是"切了一半"。

### 2.4 转换失败对照表

| 报错 | 原因 | 处理 |
|---|---|---|
| `两套 token 的键不一致` | 浅色有、深色无（或反之） | 让美工补齐，键名逐一对应 |
| `键冲突: Xxx` | 两条不同路径映射到同一个键 | 改 Figma 变量命名 |
| `暂不支持的 token 类型 "shadow"` | 用了不支持的 `$type` | 改成基础类型，或在 `src\cli.mjs` 里加分支 |
| `JSON 解析失败` | json 有 BOM 或尾逗号 | 用编辑器校验一遍 |
| `解压失败` | zip 结构不对 / 系统缺 tar | 解压成目录后再转 |
| `没找到 node` | PATH 与豆包运行环境都没有 node | `winget install OpenJS.NodeJS.LTS` |

### 2.5 换新令牌后的收尾

1. 重新编译主题库：`powershell -ExecutionPolicy Bypass -File Tools\Themes\build.ps1`
2. 打开 `Tools\ThemeDemo` 逐页看一遍，重点看深色
3. 有控件显示异常（比如某处颜色没变）通常是新包里少了某个键，去 `Controls\*.xaml` 里搜该 `DynamicResource` 名字确认

---

## 第三部分：装进自己的 WPF 工程

### 3.1 加工程引用

```xml
<ItemGroup>
  <ProjectReference Include="..\..\Tools\Themes\AeroFuelDetect.Themes.csproj" />
</ItemGroup>
```

用工程引用而不是拷 dll：改了 XAML 重新编译就生效，也不会有版本对不上的问题。程序集名固定 `AeroFuelDetect.Themes`，所以下面这些 pack URI 与工程放在哪一级目录无关。

目标框架要求 `net8.0-windows` 及以上、`UseWPF=true`。

### 3.2 挂主题：在 App.xaml 里声明一次

```xml
<Application.Resources>
  <ResourceDictionary>
    <ResourceDictionary.MergedDictionaries>
      <ResourceDictionary Source="pack://application:,,,/AeroFuelDetect.Themes;component/Theme.Light.xaml" />
    </ResourceDictionary.MergedDictionaries>
    <!-- 自己的资源照旧写在这里，互不影响 -->
    <DrawingImage x:Key="AircraftAppIcon"> ... </DrawingImage>
  </ResourceDictionary>
</Application.Resources>
```

主题必须占 `MergedDictionaries[0]`，后面的切换都基于这个位置。

**不要**改成在 `OnStartup` 里第一次 `new ResourceDictionary().Add()`：主题字典是懒加载的，第一次挂的时候字典内部跨文件的资源引用可能还没就绪，会出现"控件静默退回系统默认外观"甚至启动闪退。声明在 App.xaml 里最稳。

### 3.3 切主题：只替换第 0 项

```csharp
public static void ApplyTheme(string themeName)
{
    var kind = string.Equals(themeName, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
    Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
    {
        Source = new Uri($"pack://application:,,,/AeroFuelDetect.Themes;component/Theme.{kind}.xaml")
    };
}
```

只要页面里的颜色都走 `DynamicResource`，替换这一下就整体变色，不需要重建窗口，也不需要通知控件。

需要额外处理的是**不吃 DynamicResource 的东西**：

- 图表（LiveCharts / OxyPlot / 自己画的）：颜色是普通 CLR 属性，切换后要读一遍令牌重新赋值再刷新。demo 里的 `ChartTheme.cs` 就是这套写法。
- 代码里 `new SolidColorBrush(Color.FromRgb(...))` 的地方：改成从 `Application.Current.TryFindResource("Xxx.Brush")` 取。
- 图片、位图图标：不跟随主题，深色下要么换一套资源，要么用 `Path` + 令牌颜色。

### 3.4 页面写法三条规矩

1. **颜色、字号、尺寸不写死**，一律 `{DynamicResource 令牌}`。写死的那一处切主题不变。
2. **跨字典不用 `StaticResource`**。主题字典第一次加载时，跨文件的 `StaticResource` / `BasedOn` 会解析成空值且不报错——控件静默变成系统默认外观（白底黑字）。要引用主题里的具名样式，用 `{DynamicResource}`；自己页面内的局部资源可以继续用 `StaticResource`。
3. **窗口显式挂样式**（WPF 不会把 Application 里的隐式 `Window` 样式套到窗口上）：

   ```xml
   <Window Style="{StaticResource Window.Default}">
   ```

   挂上之后是自绘标题栏（logo、最小化/最大化/关闭、WindowChrome 拖拽与边缘缩放）。不想换外壳就别挂，但一定要补：

   ```xml
   <Window Background="{DynamicResource Window.Background.Brush}"
           Foreground="{DynamicResource Primary.Text.Brush}">
   ```

   否则切深色时窗口底色还是系统白。

### 3.5 老工程迁移顺序（重要）

已有工程通常是满屏 `StaticResource`，不要一次性全改。按这个顺序：

1. 加 `ProjectReference` + 改 `App.xaml`（此时界面外观基本不变，只是资源多挂了一层）。
2. 改 `ThemeHelper` 之类的切换方法为"替换 `[0]`"，先让**切换本身**跑通。
3. 删掉工程里原有的 `Themes\LightTheme.xaml` / `DarkTheme.xaml`。留着会和主题库的隐式样式重复定义，谁后加载谁赢，排查极难。
4. 按页面逐个把颜色类 `StaticResource` 换成 `DynamicResource`。查漏：

   ```
   Select-String -Path *.xaml,Views\*.xaml -Pattern 'StaticResource'
   ```

   业务自己的资源键（图标、模板、转换器）不用动，只换颜色/字号/尺寸。
5. 最后处理窗口外壳与图表这两块特殊逻辑。

### 3.6 控件不用写 Style

主题库全部是**隐式样式**，控件类仍是系统原生类型，页面里直接写：

```xml
<Button Content="开始" />          <!-- 自动是主题按钮 -->
<TextBox Text="{Binding SampleNo}" />
<TabControl> ... </TabControl>
```

需要变体时用命名样式：

| 资源键 | 用途 |
|---|---|
| `Button.Accent` / `Button.Danger` | 主按钮 / 危险按钮 |
| `Card` / `Card.Flat` / `Card.Floating` / `Card.HeaderStrip` | 卡片、无边框卡片、浮层、标题条 |
| `Card.Title` / `Card.Caption` / `Chip` / `Status.Dot` | 卡片内文案、标签、状态点 |
| `TextBox.Validated` / `PasswordBox.Validated` | 校验态（红框 + 感叹号徽标） |
| `Toast` / `Toast.Info|Success|Warn|Error` | 轻提示 |
| `EmptyState` / `Loading.*` / `Skeleton` | 空态 / 加载态 / 骨架屏 |
| `NavRail` / `NavRailItem` | 左侧导航 |
| `TabItem.Closable` | 可关闭页签（关闭动作业务接） |
| `GridViewItemStyle` / `GridViewColumnHeaderStyle` | ListView + GridView 必须显式指定 |

几个必须显式写的地方：

```xml
<!-- ListView 用 GridView 时，行与列头的样式要显式给，否则退回系统样式 -->
<ListView ItemContainerStyle="{StaticResource GridViewItemStyle}">
  <ListView.View>
    <GridView ColumnHeaderContainerStyle="{StaticResource GridViewColumnHeaderStyle}">

<!-- DataGrid 编辑态的输入框 -->
<DataGridTextColumn EditingElementStyle="{StaticResource DataGrid.EditingTextBox}" />

<!-- 校验 -->
<TextBox Style="{StaticResource TextBox.Validated}" />
```

### 3.7 接入自检清单

- [ ] `App.xaml` 的 `MergedDictionaries[0]` 是 `Theme.Light.xaml`
- [ ] 切换方法只替换 `[0]`，不 `Clear()` 也不 `Add()`
- [ ] 工程里没有残留的旧主题字典
- [ ] 页面里没有写死颜色的 `Background="#..."`、`Foreground="#..."`
- [ ] 颜色类引用都是 `DynamicResource`
- [ ] 窗口要么挂了 `Window.Default`，要么补了 `Background` / `Foreground`
- [ ] 图表在切换后重新赋色并刷新
- [ ] 深色下逐页走一遍，没有白底黑字的残留控件

### 3.8 常见现象对照

| 现象 | 原因 | 处理 |
|---|---|---|
| 切主题只有一部分变色 | 漏改的 `StaticResource` | 全文搜出来逐个替换 |
| 某个输入框变白底黑字 | 该控件套了项目自己的局部 `Style`，顶掉了隐式样式 | 删掉局部 `Style`，或改成 `BasedOn` 主题里的具名样式 |
| 启动直接闪退，退出码 `0xE0434352` | 主题在 `OnStartup` 里第一次 `Add`，或某处跨字典 `StaticResource` 解析失败 | 改成 App.xaml 声明；检查是否有跨字典引用 |
| 进程无声消失（`0xC00000FD`） | `ControlTemplate` 里引用了不存在的跨字典资源 | 同上，模板内的引用改同文件或 `DynamicResource` |
| 设计器里满屏"找不到资源" | 设计器不加载 App.xaml 的资源链 | 忽略，以运行时为准 |
| 某块区域颜色不变 | 新令牌包里缺了这个键 | 在 `Controls\*.xaml` 搜该键名，让美工补 |

---

## 附：三块代码的日常命令

```
# 设计稿更新 → 重新生成令牌
powershell -ExecutionPolicy Bypass -File Tools\build-figma2xaml.ps1 -In 设计包.zip -Out Tools\Themes\Tokens

# 编译主题库 + demo 并启动
powershell -ExecutionPolicy Bypass -File Tools\build-theme.ps1 -Run

# 只编主题库
powershell -ExecutionPolicy Bypass -File Tools\Themes\build.ps1

# 出图做前后对比（改完主题库必做）
Tools\bin\ThemeDemo.exe --shots .\shots

# 界面点一遍的回归
powershell -ExecutionPolicy Bypass -File Tools\ThemeDemo\ui-smoke.ps1
```

改完主题库如果没有 0 警告 0 错误，或者 demo 出图 exit 不为 0，不要去接业务工程。