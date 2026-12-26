// MotionBlendClock.swift - when and how much to blend: the Swift copy of RoeSnip.Core's
// Recording/MotionBlendClock.cs (change both together; that file explains the idea). Times are ns on
// the take's media clock. Pure arithmetic, no Apple framework.

struct BlendStep {
    var held: Float
    var next: Float
    var end: Bool
    var emit: Bool
    var stamp: Int64
}

final class MotionBlendClock {
    /// Slower recordings keep whole frames (see MotionBlendClock.MinFps).
    static let minFps = 15
    private static let window = 24
    private static let minSamples = 8

    private let interval: Int64
    private let quiet: Int64
    /// How far behind "now" to step when no newer frame has come.
    let lag: Int64
    private var deltas: [Int64] = []
    private var lastChange: Int64?
    private var fast = false

    private(set) var running = false
    private(set) var inputs = 0
    private(set) var outputs = 0
    private var start: Int64 = 0
    private var cursor: Int64 = 0
    private var fadeFrom: Int64 = 0
    private var fadeTo: Int64?
    private var mixed = false
    private var heldShown = false

    init(fps: Int) {
        interval = 1_000_000_000 / Int64(max(1, fps))
        quiet = max(250_000_000, 2 * interval)
        lag = max(2 * interval, 50_000_000)
    }

    /// A source frame at its presentation time.
    func observe(_ t: Int64) {
        guard let last = lastChange else {
            lastChange = t
            return
        }
        guard t > last else { return }
        lastChange = t
        let delta = t - last
        if delta > quiet {
            deltas.removeAll(keepingCapacity: true)
            fast = false
            return
        }
        if deltas.count == MotionBlendClock.window { deltas.removeFirst() }
        deltas.append(delta)
        guard deltas.count >= MotionBlendClock.minSamples else { return }
        let sorted = deltas.sorted()
        let spacing = min(sorted[sorted.count / 2], deltas.reduce(0, +) / Int64(deltas.count))
        fast = fast ? sorted[sorted.count / 4] * 103 <= interval * 100 : spacing * 110 <= interval * 100
    }

    /// The source is faster than the take right now.
    func active(_ now: Int64) -> Bool {
        guard fast, let last = lastChange else { return false }
        return now - last <= quiet
    }

    func begin(shownFrom: Int64, lastStamp: Int64) {
        start = max(shownFrom, lastStamp + interval - interval / 2)
        cursor = start
        fadeTo = nil
        mixed = false
        heldShown = false
        running = true
        inputs += 1
    }

    func end() { running = false }

    /// A new frame: step to its time fades to it, then it becomes the held one with arrived().
    func arrive(_ shownFrom: Int64) {
        fadeFrom = cursor
        fadeTo = max(shownFrom, cursor)
        inputs += 1
    }

    func arrived() {
        fadeTo = nil
        if cursor > start { mixed = true }
        heldShown = false
    }

    /// The next piece of work up to `limit` (an arriving frame's time while one is), nil when none.
    func step(_ limit: Int64) -> BlendStep? {
        let until = fadeTo ?? limit
        guard running, until > cursor else { return nil }
        if fadeTo == nil, heldShown, !mixed, cursor == start, until - start > interval {
            start += (until - start - 1) / interval * interval // a still picture: nothing to write
            cursor = start
        }
        let stop = min(until, start + interval)
        let share = Double(stop - cursor) / Double(interval)
        var fade = 0.0
        if let to = fadeTo {
            fade = (Double(stop + cursor) / 2 - Double(fadeFrom)) / Double(to - fadeFrom)
            mixed = true
        }
        cursor = stop
        var result = BlendStep(held: Float(share * (1 - fade)), next: Float(share * fade), end: false, emit: false, stamp: 0)
        guard stop == start + interval else { return result }
        result.end = true
        result.emit = mixed || !heldShown
        result.stamp = start + interval / 2
        if !mixed { heldShown = true }
        if result.emit { outputs += 1 }
        start += interval
        mixed = false
        return result
    }
}
