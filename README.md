# Power Meter · عداد الكهرباء

See how many watts your computer and screen draw, and what they cost each day, week and month. You enter only your price per kWh and your currency.

![Power Meter](docs/screenshot.png)

*The screenshot shows sample data.*

## Download

Get the latest files from [Releases](../../releases/latest).

| System | File | Status |
|---|---|---|
| Windows 10 and 11 | `PowerMeter.exe` | Tested on one Windows 11 desktop |
| macOS 13 or later, Apple silicon and Intel | No download yet: [build it from source](#build) | Experimental: not yet built or tested on a Mac |

The apps are not signed with a paid certificate, so the system warns you the first time.

- **Windows:** choose *More info*, then *Run anyway*.
- **macOS:** move the app to Applications and try to open it. Then go to *System Settings > Privacy & Security* and choose *Open Anyway*.

Turn on *Start with Windows* or *Start at login*. Time when the app is not running is not counted.

## How accurate is it?

| Part | How it is read |
|---|---|
| Intel processor on Windows | Measured, when Windows publishes its energy counters. Otherwise estimated from load |
| NVIDIA graphics card | Measured |
| AMD or Intel graphics card | Fixed estimate |
| Windows laptop on battery | Measured at the battery |
| Mac | Measured by the Mac's own power sensor when it can be read. Otherwise estimated from load |
| Screen | Estimated from its size |
| Motherboard, disks, fans, power-supply loss | Typical values |

The app marks estimated parts. For an exact figure, use a plug-in power meter.

## Your data

Everything stays on your computer. The app makes no network connections. The history is a CSV file that opens in Excel:

- Windows: `Documents\PowerMeter\history.csv`
- macOS: `~/Library/Application Support/PowerMeter/history.csv`

A new price applies from today on, and earlier days keep the price they had.

## Build

- Windows: `powershell -ExecutionPolicy Bypass -File windows\build.ps1`. It uses the compiler that comes with Windows.
- macOS: `bash mac/build.sh`. It needs the Xcode command line tools.

---

<div dir="rtl">

## بالعربي

برنامج بيحسب كم واط بيسحب جهازك وشاشتك، وكم التكلفة كل يوم وأسبوع وشهر. بتدخل بس سعر الكيلو والعملة.

- **التحميل:** من صفحة [Releases](../../releases/latest). للويندوز `PowerMeter.exe`. نسخة الماك كودها موجود، وملف التحميل لسا مش جاهز.
- **نسخة الماك تجريبية:** لسا ما انبنت ولا تجربت على ماك.
- **تحذير أول تشغيل:** طبيعي، لأن البرنامج مش موقّع بشهادة مدفوعة. بالويندوز اضغط *More info* وبعدها *Run anyway*. بالماك افتح *Privacy & Security* من الإعدادات واضغط *Open Anyway*.
- **الدقة:** اللي إله حساس بينقاس، والباقي تقدير والبرنامج بيكتب جنبه إنه تقدير. للرقم المضبوط استعمل عداد على الفيش.
- **بياناتك:** بتضل على جهازك، والبرنامج ما بيتصل بالإنترنت.

</div>

## License

[MIT](LICENSE)
