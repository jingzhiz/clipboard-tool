using System.Runtime.CompilerServices;

// 测试工程（tests\ClipboardBridge.QA）需要直接使用 App 内部的引擎、平台接口与托盘上下文进行无 UI/锁屏环境模拟。
[assembly: InternalsVisibleTo("ClipboardBridge.QA")]
