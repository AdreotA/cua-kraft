# agent/ext

Extensions live here, one feature per file (or per subfolder). They are compiled into both `kraft.exe` and
`kraftw.exe` and discovered at start-up via reflection. Interfaces: `agent/Extensions.cs`.
How to write one: `CUSTOMIZING.md`, section "Extensions". Example: `examples/ext/ExampleExtension.cs`.
