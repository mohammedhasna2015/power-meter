import AppKit
import Charts
import IOKit
import IOKit.ps
import ServiceManagement
import SwiftUI

// MARK: - Language

var arabic = false
func L(_ ar: String, _ en: String) -> String { arabic ? ar : en }

// MARK: - Sensors

struct Reading {
    var computer = 0.0, screen = 0.0  // watts at the wall
    var measured = false              // false: estimated from processor load
    var displayOn = true
}

final class Sensors {
    private var lastTicks: [UInt32] = []
    let laptop: Bool = {
        guard let info = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
              let list = IOPSCopyPowerSourcesList(info)?.takeRetainedValue() as? [CFTypeRef] else { return false }
        return list.contains { source in
            let d = IOPSGetPowerSourceDescription(info, source)?.takeUnretainedValue() as? [String: Any]
            return d?[kIOPSTypeKey] as? String == kIOPSInternalBatteryType
        }
    }()

    func read() -> Reading {
        var r = Reading()
        let load = cpuLoad()
        var system = 0.0
        // PSTR is the whole Mac: processor, graphics, memory and any built-in screen.
        if smc_read("PSTR", &system) == 0, system > 0.3, system < 2000 {
            r.measured = true
        } else if let battery = batteryDraw() {
            system = battery
            r.measured = true
        } else {
            system = laptop ? 5 + load * 28 : 12 + load * 60
        }
        r.computer = system / 0.88  // charger or power-supply efficiency

        // An external screen's draw follows its area: about 31 W for a common 27-inch monitor.
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        CGGetOnlineDisplayList(16, &ids, &count)
        r.displayOn = false
        for id in ids.prefix(Int(count)) {
            let asleep = CGDisplayIsAsleep(id) != 0
            if !asleep { r.displayOn = true }
            if CGDisplayIsBuiltin(id) != 0 { continue }
            let mm = CGDisplayScreenSize(id)
            let area = Double(mm.width * mm.height) / 100
            r.screen += asleep ? 0.5 : (area > 100 && area < 20000 ? area * 0.0152 : 25)
        }
        return r
    }

    private func batteryDraw() -> Double? {
        let service = IOServiceGetMatchingService(0, IOServiceMatching("AppleSmartBattery"))
        guard service != 0 else { return nil }
        defer { IOObjectRelease(service) }
        func value(_ key: String) -> NSNumber? {
            IORegistryEntryCreateCFProperty(service, key as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? NSNumber
        }
        guard value("ExternalConnected")?.boolValue == false,
              let mv = value("Voltage")?.doubleValue, let ma = value("Amperage")?.int64Value, ma < 0 else { return nil }
        let watts = mv * Double(-ma) / 1_000_000
        return watts > 0.3 && watts < 400 ? watts : nil
    }

    private func cpuLoad() -> Double {
        var info = host_cpu_load_info()
        var size = mach_msg_type_number_t(MemoryLayout<host_cpu_load_info>.stride / MemoryLayout<integer_t>.stride)
        let ok = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(size)) {
                host_statistics(mach_host_self(), HOST_CPU_LOAD_INFO, $0, &size)
            }
        }
        guard ok == KERN_SUCCESS else { return 0.1 }
        let t = info.cpu_ticks
        let now = [t.0, t.1, t.2, t.3]  // user, system, idle, nice
        defer { lastTicks = now }
        guard lastTicks.count == 4 else { return 0.1 }
        let d = zip(now, lastTicks).map { Double($0 &- $1) }
        let total = d.reduce(0, +)
        return total > 0 ? 1 - d[2] / total : 0.1
    }
}

// MARK: - History

struct Day: Identifiable {
    var date: Date
    var seconds = 0.0, pcWh = 0.0, monWh = 0.0, price = 0.0
    var id: Date { date }
    var kwh: Double { (pcWh + monWh) / 1000 }
    var cost: Double { kwh * price }
}

struct Sum {
    var days = 0, seconds = 0.0, pc = 0.0, mon = 0.0, cost = 0.0
    var kwh: Double { pc + mon }
    init(_ list: [Day]) {
        days = list.count
        for d in list { seconds += d.seconds; pc += d.pcWh / 1000; mon += d.monWh / 1000; cost += d.cost }
    }
}

var calendar: Calendar = {
    var c = Calendar(identifier: .gregorian)
    c.timeZone = .autoupdatingCurrent
    return c
}()

@MainActor
final class Meter: ObservableObject {
    static let folder: URL = {
        if let test = ProcessInfo.processInfo.environment["POWERMETER_DIR"] { return URL(fileURLWithPath: test) }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("PowerMeter")
    }()

    @Published var days: [Date: Day] = [:]
    @Published var reading = Reading()
    @Published var price = 0.0
    @Published var currency = ""
    @Published var isArabic = false { didSet { arabic = isArabic } }
    @Published var error: String?

    private let sensors = Sensors()
    private var last = Date()
    private var ticks = 0
    private var timer: Timer?
    private var activity: NSObjectProtocol?
    private let format: DateFormatter = {
        let f = DateFormatter()
        f.calendar = Calendar(identifier: .gregorian)
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd"
        return f
    }()
    private var csv: URL { Self.folder.appendingPathComponent("history.csv") }
    private var ini: URL { Self.folder.appendingPathComponent("settings.ini") }

    init() {
        isArabic = Locale.preferredLanguages.first?.hasPrefix("ar") ?? false
        try? FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
        load()
        arabic = isArabic
        // Without this, macOS slows the timer of an app that has no window open.
        activity = ProcessInfo.processInfo.beginActivity(options: .userInitiatedAllowingIdleSystemSleep, reason: "Recording power use")
        _ = sensors.read()
        let t = Timer(timeInterval: 2, repeats: true) { [weak self] _ in MainActor.assumeIsolated { self?.tick() } }
        RunLoop.main.add(t, forMode: .common)
        timer = t
        let save: (Notification) -> Void = { [weak self] _ in MainActor.assumeIsolated { self?.saveDays() } }
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main, using: save)
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main, using: save)
    }

    var today: Date { calendar.startOfDay(for: Date()) }

    private func tick() {
        let now = Date(), dt = now.timeIntervalSince(last)
        last = now
        reading = sensors.read()
        var d = days[today] ?? Day(date: today, price: price)
        if dt > 0 && dt < 10 {  // a long gap means the Mac was asleep: not counted
            d.seconds += dt
            d.pcWh += reading.computer * dt / 3600
            d.monWh += reading.screen * dt / 3600
        }
        days[today] = d
        ticks += 1
        if ticks % 15 == 0 { saveDays() }
    }

    private func load() {
        if let text = try? String(contentsOf: csv, encoding: .utf8) {
            for line in text.split(whereSeparator: \.isNewline).dropFirst() {
                let p = line.split(separator: ",", omittingEmptySubsequences: false).map(String.init)
                guard p.count >= 5, let date = format.date(from: p[0]), let s = Double(p[1]),
                      let a = Double(p[2]), let b = Double(p[3]), let c = Double(p[4]) else { continue }
                let day = calendar.startOfDay(for: date)
                days[day] = Day(date: day, seconds: s, pcWh: a, monWh: b, price: c)
            }
        }
        if let text = try? String(contentsOf: ini, encoding: .utf8) {
            for line in text.split(whereSeparator: \.isNewline) {
                let p = line.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false).map(String.init)
                guard p.count == 2 else { continue }
                if p[0] == "price" { price = Double(p[1]) ?? 0 }
                if p[0] == "currency" { currency = p[1] }
                if p[0] == "lang" { isArabic = p[1] == "ar" }
            }
        }
    }

    func saveDays() {
        var out = "date,seconds_on,pc_wh,monitor_wh,price_per_kwh,total_kwh,cost\n"
        for d in days.values.sorted(by: { $0.date < $1.date }) {
            out += "\(format.string(from: d.date)),\(fixed(d.seconds, 0)),\(fixed(d.pcWh, 3)),\(fixed(d.monWh, 3)),\(d.price),\(fixed(d.kwh, 4)),\(fixed(d.cost, 4))\n"
        }
        write(out, to: csv)
    }

    func saveSettings() {
        write("price=\(price)\ncurrency=\(currency)\nlang=\(isArabic ? "ar" : "en")\n", to: ini)
    }

    private func write(_ text: String, to url: URL) {
        do { try text.write(to: url, atomically: true, encoding: .utf8); error = nil }
        catch { self.error = error.localizedDescription }
    }

    // A new price applies from today on. Earlier days keep theirs unless they never had one.
    func setPrice(_ p: Double) {
        price = p
        for (k, d) in days where k >= today || d.price == 0 { days[k]?.price = p }
        saveSettings()
        saveDays()
    }

    // Weeks start on Saturday in Arabic and on Monday in English.
    func weekStart(_ d: Date) -> Date {
        let weekday = calendar.component(.weekday, from: d)  // Sunday = 1
        return calendar.date(byAdding: .day, value: -((weekday + (isArabic ? 0 : 5)) % 7), to: calendar.startOfDay(for: d))!
    }
    func week(_ start: Date) -> [Day] {
        let end = calendar.date(byAdding: .day, value: 7, to: start)!
        return days.values.filter { $0.date >= start && $0.date < end }
    }
    func month(_ any: Date) -> [Day] {
        days.values.filter { calendar.isDate($0.date, equalTo: any, toGranularity: .month) }.sorted { $0.date < $1.date }
    }
    func money(_ v: Double) -> String { price > 0 || v > 0 ? fixed(v, 2) + (currency.isEmpty ? "" : " " + currency) : "—" }
}

func fixed(_ v: Double, _ digits: Int) -> String { String(format: "%.\(digits)f", locale: Locale(identifier: "en_US_POSIX"), v) }
func duration(_ s: Double) -> String { let m = Int(s / 60); return "\(m / 60)" + L(" س ", "h ") + "\(m % 60)" + L(" د", "m") }
func kwh(_ v: Double, _ digits: Int = 3) -> String { fixed(v, digits) + L(" كيلو", " kWh") }
let arMonths = ["كانون الثاني", "شباط", "آذار", "نيسان", "أيار", "حزيران", "تموز", "آب", "أيلول", "تشرين الأول", "تشرين الثاني", "كانون الأول"]
let arDays = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"]
let enNames: DateFormatter = { let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); return f }()
func dayMonth(_ d: Date) -> String {
    let c = calendar.dateComponents([.day, .month], from: d)
    return arabic ? "\(c.day!)/\(c.month!)" : "\(c.day!) \(enNames.shortMonthSymbols[c.month! - 1])"
}
func dayName(_ d: Date) -> String {
    let w = calendar.component(.weekday, from: d) - 1
    return (arabic ? arDays[w] : enNames.shortWeekdaySymbols[w]) + " " + dayMonth(d)
}
func monthName(_ d: Date) -> String {
    let c = calendar.dateComponents([.year, .month], from: d)
    return (arabic ? arMonths[c.month! - 1] : enNames.monthSymbols[c.month! - 1]) + " \(c.year!)"
}
func parseNumber(_ s: String) -> Double? {
    let t = s.trimmingCharacters(in: .whitespaces).map { ch -> String in
        if let n = ch.wholeNumberValue { return String(n) }  // also reads Arabic digits
        return ch == "," || ch == "٫" ? "." : String(ch)
    }.joined()
    guard let v = Double(t), v.isFinite, v >= 0, v < 1_000_000 else { return nil }
    return v
}

// MARK: - Interface

let blue = Color(red: 0x33 / 255, green: 0x8c / 255, blue: 0xed / 255)
let orange = Color(red: 0xe7 / 255, green: 0x66 / 255, blue: 0x24 / 255)

struct Card<Content: View>: View {
    @ViewBuilder var content: Content
    var body: some View {
        VStack(alignment: .leading, spacing: 4) { content }
            .padding(14)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .background(RoundedRectangle(cornerRadius: 10).fill(Color(white: 0.1)))
    }
}

struct Stat: View {
    var title: String, value: String, line: String, note: String
    var body: some View {
        Card {
            Text(title).foregroundStyle(.secondary)
            Text(value).font(.system(size: 26, weight: .semibold)).lineLimit(1).minimumScaleFactor(0.4)
            Text(line)
            Text(note).foregroundStyle(.secondary)
        }
    }
}

struct SumRow: View {
    @EnvironmentObject var meter: Meter
    var title: String, sum: Sum, bold = false
    var body: some View {
        HStack {
            Text(title).frame(maxWidth: .infinity, alignment: .leading)
            ForEach(Array([duration(sum.seconds), fixed(sum.pc, 3), fixed(sum.mon, 3), fixed(sum.kwh, 3), meter.money(sum.cost)].enumerated()), id: \.offset) {
                Text($0.element).frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .fontWeight(bold ? .semibold : .regular)
        .monospacedDigit()
        .padding(.vertical, 6).padding(.horizontal, 10)
        .background(RoundedRectangle(cornerRadius: 6).fill(Color(white: bold ? 0.16 : 0.1)))
    }
}

struct MainView: View {
    @EnvironmentObject var meter: Meter
    @State private var month = Date()
    @State private var priceText = ""
    @State private var currencyText = ""
    @State private var message = ""
    @State private var auto = SMAppService.mainApp.status == .enabled
    @State private var hovered: Int?

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                if let e = meter.error { Text(L("تعذر حفظ السجل: ", "Could not save the history: ") + e).foregroundStyle(.yellow) }
                stats
                Text(source).foregroundStyle(.secondary)
                settings
                history
            }.padding(18)
        }
        .frame(minWidth: 860, minHeight: 560)
        .background(Color(white: 0.06))
        .preferredColorScheme(.dark)
        .environment(\.layoutDirection, meter.isArabic ? .rightToLeft : .leftToRight)
        .onAppear { priceText = fixedPrice; currencyText = meter.currency }
    }

    var fixedPrice: String { meter.price == meter.price.rounded() ? fixed(meter.price, 0) : "\(meter.price)" }

    var source: String {
        meter.reading.measured
            ? L("سحب الجهاز مقاس من حساس الماك، والشاشة الخارجية تقدير حسب حجمها.", "The Mac is measured by its own sensor. An external screen is estimated from its size.")
            : L("هالجهاز ما فيه حساس مقروء، فالأرقام تقدير حسب شغل المعالج.", "This Mac has no readable sensor, so the numbers are estimated from processor load.")
    }

    var stats: some View {
        let r = meter.reading
        let t = Sum(meter.days[meter.today].map { [$0] } ?? [])
        let w = Sum(meter.week(meter.weekStart(Date())))
        let m = Sum(meter.month(Date()))
        return HStack(spacing: 12) {
            Stat(title: L("السحب الآن", "Drawing now"), value: fixed(r.computer + r.screen, 0) + L(" واط", " W"),
                 line: L("الجهاز: ", "Computer: ") + fixed(r.computer, 0), note: L("الشاشة الخارجية: ", "External screen: ") + fixed(r.screen, 0))
            Stat(title: L("تكلفة اليوم", "Cost today"), value: meter.money(t.cost), line: kwh(t.kwh), note: L("اشتغل ", "On for ") + duration(t.seconds))
            Stat(title: L("تكلفة هالأسبوع", "Cost this week"), value: meter.money(w.cost), line: kwh(w.kwh, 2), note: L("اشتغل ", "On for ") + duration(w.seconds))
            Stat(title: L("تكلفة هالشهر", "Cost this month"), value: meter.money(m.cost), line: kwh(m.kwh, 2),
                 note: L("معدل يوم التشغيل ", "Average day ") + kwh(m.kwh / Double(max(1, m.days)), 2))
        }.fixedSize(horizontal: false, vertical: true)
    }

    var settings: some View {
        Card {
            HStack {
                Text(L("سعر الكهرباء", "Electricity price")).font(.headline)
                Spacer()
                Text(message)
                Toggle(L("شغّله لحاله مع الماك", "Start at login"), isOn: Binding(get: { auto }, set: setAuto))
                Button(L("حفظ", "Save"), action: save).buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
            HStack(spacing: 12) {
                VStack(alignment: .leading) {
                    Text(L("سعر الكيلوواط", "Price per kWh")).foregroundStyle(.secondary)
                    TextField("", text: $priceText).textFieldStyle(.roundedBorder).accessibilityLabel(L("سعر الكيلوواط", "Price per kWh"))
                }
                VStack(alignment: .leading) {
                    Text(L("العملة", "Currency")).foregroundStyle(.secondary)
                    TextField("", text: $currencyText).textFieldStyle(.roundedBorder).accessibilityLabel(L("العملة", "Currency"))
                }
            }
        }
    }

    var history: some View {
        let list = meter.month(month)
        let weeks = Array(Set(list.map { meter.weekStart($0.date) })).sorted(by: >)
        return Card {
            HStack {
                Button(L("الشهر السابق", "Previous month")) { move(-1) }
                Text(monthName(month)).font(.headline).frame(minWidth: 150)
                Button(L("الشهر التالي", "Next month")) { move(1) }
                    .disabled(calendar.isDate(month, equalTo: Date(), toGranularity: .month))
                Spacer()
                Button(L("ملف السجل", "History file")) { NSWorkspace.shared.open(Meter.folder) }
                Button(L("English", "عربي")) { meter.isArabic.toggle(); meter.saveSettings(); message = "" }
            }
            HStack(spacing: 14) {
                Text(L("كيلوواط ساعة لكل يوم", "kWh per day")).foregroundStyle(.secondary)
                key(blue, L("الجهاز", "Computer"))
                key(orange, L("الشاشة الخارجية", "External screen"))
                Spacer()
                if let h = hovered, let d = list.first(where: { calendar.component(.day, from: $0.date) == h }) {
                    Text("\(dayName(d.date)) · \(kwh(d.kwh)) · \(meter.money(d.cost)) · \(duration(d.seconds))")
                }
            }.padding(.top, 6)
            chart(list)
            HStack {
                ForEach([L("اليوم", "Day"), L("مدة التشغيل", "Time on"), L("الجهاز (كيلو)", "Computer (kWh)"), L("الشاشة (كيلو)", "Screen (kWh)"), L("المجموع (كيلو)", "Total (kWh)"), L("التكلفة", "Cost")], id: \.self) {
                    Text($0).foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading)
                }
            }.padding(.horizontal, 10).padding(.top, 10)
            SumRow(title: L("مجموع الشهر", "Month total"), sum: Sum(list), bold: true)
            if list.isEmpty {
                Text(L("ما في تسجيل بهالشهر", "Nothing recorded this month")).foregroundStyle(.secondary).padding(10)
            } else {
                Text(L("مجموع كل أسبوع (من السبت للجمعة)", "Weekly totals (Monday to Sunday)")).font(.headline).padding(.top, 10)
                ForEach(weeks, id: \.self) { s in
                    SumRow(title: L("من ", "") + dayMonth(s) + L(" لـ ", " to ") + dayMonth(calendar.date(byAdding: .day, value: 6, to: s)!), sum: Sum(meter.week(s)))
                }
                Text(L("كل يوم", "Every day")).font(.headline).padding(.top, 10)
                ForEach(list.reversed()) { d in SumRow(title: dayName(d.date), sum: Sum([d])) }
            }
        }
    }

    func chart(_ list: [Day]) -> some View {
        let count = calendar.range(of: .day, in: .month, for: month)?.count ?? 31
        return Chart(list) { d in
            let n = calendar.component(.day, from: d.date)
            BarMark(x: .value("Day", n), y: .value("kWh", d.pcWh / 1000), width: 14).foregroundStyle(blue)
            BarMark(x: .value("Day", n), y: .value("kWh", d.monWh / 1000), width: 14).foregroundStyle(orange)
        }
        .chartXScale(domain: 0...(count + 1))
        .chartXAxis { AxisMarks(values: [1, 5, 10, 15, 20, 25, 30]) { _ in AxisValueLabel() } }
        .chartOverlay { proxy in
            GeometryReader { geo in
                Rectangle().fill(.clear).contentShape(Rectangle()).onContinuousHover { phase in
                    if case .active(let p) = phase, let x: Double = proxy.value(atX: p.x - geo[proxy.plotAreaFrame].origin.x) { hovered = Int(x.rounded()) }
                    else { hovered = nil }
                }
            }
        }
        .frame(height: 170)
        .environment(\.layoutDirection, .leftToRight)
    }

    func key(_ c: Color, _ s: String) -> some View {
        HStack(spacing: 6) { RoundedRectangle(cornerRadius: 2).fill(c).frame(width: 10, height: 10); Text(s) }
    }

    func move(_ n: Int) { month = calendar.date(byAdding: .month, value: n, to: month) ?? month }

    func save() {
        guard let p = parseNumber(priceText) else { message = L("سعر الكيلو مش رقم صحيح", "The price is not a valid number"); return }
        meter.currency = currencyText.split(whereSeparator: \.isNewline).joined(separator: " ").trimmingCharacters(in: .whitespaces)
        meter.setPrice(p)
        priceText = fixedPrice
        message = meter.error == nil ? L("تم الحفظ ✓", "Saved ✓") : ""
    }

    func setAuto(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
            message = ""
        } catch { message = error.localizedDescription }
        auto = SMAppService.mainApp.status == .enabled
    }
}

@main
struct PowerMeterApp: App {
    @StateObject private var meter = Meter()
    var body: some Scene {
        Window("Power Meter", id: "main") { MainView().environmentObject(meter) }
            .defaultSize(width: 1000, height: 820)
        MenuBarExtra {
            MenuItems().environmentObject(meter)
        } label: {
            Image(systemName: "bolt.fill")
            Text(fixed(meter.reading.computer + meter.reading.screen, 0) + " W")
        }
    }
}

struct MenuItems: View {
    @EnvironmentObject var meter: Meter
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        let t = Sum(meter.days[meter.today].map { [$0] } ?? [])
        Text(L("اليوم: ", "Today: ") + kwh(t.kwh) + " · " + meter.money(t.cost))
        Button(L("فتح", "Open")) { openWindow(id: "main"); NSApp.activate(ignoringOtherApps: true) }
        Button(L("إيقاف التسجيل وخروج", "Stop recording and quit")) { NSApp.terminate(nil) }
    }
}
