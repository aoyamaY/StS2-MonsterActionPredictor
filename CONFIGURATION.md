# Monster Action Predictor 配置说明

配置文件名为 `MonsterActionPredictor.config.json`，位于游戏 Mod 目录：

```text
Slay the Spire 2/mods/MonsterActionPredictor/MonsterActionPredictor.config.json
```

修改配置后需要重启游戏，Mod 只会在初始化时读取一次配置。

## 常规配置

默认配置文件仅显示常用选项：

```json
{
  "predictionScale": 0.6,
  "predictionOpacity": 0.5
}
```

- `predictionScale`：预测图标缩放，允许范围为 `0.1`～`3.0`。
- `predictionOpacity`：预测图标透明度，允许范围为 `0.0`～`1.0`。

## 预测位置

预测区域的最右边以对应怪物血条的最右边为基准，并默认向右偏移 `18 px`。

计算规则：

```text
预测右边缘 = 血条右边缘 + 18 px + predictionHorizontalOffset
```

## 隐藏调试选项

以下选项不会出现在默认配置文件中，但可以手动添加：

```json
{
  "predictionScale": 0.6,
  "predictionOpacity": 0.5,
  "enablePositionDebug": true,
  "predictionHorizontalOffset": 0
}
```

- `enablePositionDebug`：设为 `true` 后启用位置调试快捷键，默认值为 `false`。
- `predictionHorizontalOffset`：在默认 `18 px` 的基础上增加水平偏移，正数向右、负数向左，允许范围为 `-1000`～`1000`。

启用位置调试后：

- `Ctrl + -`：所有预测向左移动 `1 px`。
- `Ctrl + +` 或 `Ctrl + =`：所有预测向右移动 `1 px`。

每次调整都会在游戏日志中输出当前 `horizontalOffset`。确定合适的值后，将该值写入 `predictionHorizontalOffset` 即可永久保存。

配置文件必须保持为有效 JSON。不要在最后一个 `}` 后添加其他字符。
