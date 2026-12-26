// MotionBlender.swift - the pixels of the recording motion blend, on the GPU: the held and the
// arriving frame are added to a half-float sum in linear light with the weights MotionBlendClock
// gives, and a finished sum becomes a pixel buffer for the writer. sRGB texture views do the
// gamma both ways. Used on the recorder's queue only.

import CoreVideo
import Foundation
import Metal

final class MotionBlender {
    private static let shader = """
    #include <metal_stdlib>
    using namespace metal;
    struct Vertex { float4 position [[position]]; };
    vertex Vertex blend_vertex(uint id [[vertex_id]]) {
        float2 p = float2((id << 1) & 2, id & 2);
        return { float4(p * 2.0 - 1.0, 0.0, 1.0) };
    }
    fragment float4 blend_add(Vertex in [[stage_in]], texture2d<float> held [[texture(0)]],
                              texture2d<float> next [[texture(1)]], constant float2 &weight [[buffer(0)]]) {
        uint2 p = uint2(in.position.xy);
        return float4(held.read(p).rgb * weight.x + next.read(p).rgb * weight.y, weight.x + weight.y);
    }
    fragment float4 blend_resolve(Vertex in [[stage_in]], texture2d<float> sum [[texture(0)]]) {
        float4 s = sum.read(uint2(in.position.xy));
        return float4(saturate(s.rgb / max(s.a, 1e-6)), 1.0);
    }
    """
    private static let format = MTLPixelFormat.bgra8Unorm_srgb

    private let width: Int
    private let height: Int
    private let commands: MTLCommandQueue
    private let addPipeline: MTLRenderPipelineState
    private let resolvePipeline: MTLRenderPipelineState
    private let cache: CVMetalTextureCache
    private let pool: CVPixelBufferPool
    private let sum: MTLTexture
    private var held: MTLTexture
    private var next: MTLTexture
    private var sumStarted = false
    private var colorTags: CFDictionary? // the capture's colour space, so the writer converts both alike

    /// nil (with a log line) when this Mac cannot do it: the take then records whole frames.
    init?(width: Int, height: Int) {
        guard let device = MTLCreateSystemDefaultDevice(), let commands = device.makeCommandQueue() else {
            log("motion blend unavailable (no Metal device); recording whole frames only")
            return nil
        }
        func texture(_ format: MTLPixelFormat, _ usage: MTLTextureUsage) -> MTLTexture? {
            let d = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: format, width: width, height: height,
                mipmapped: false)
            d.storageMode = .private
            d.usage = usage
            return device.makeTexture(descriptor: d)
        }
        var cache: CVMetalTextureCache?
        CVMetalTextureCacheCreate(kCFAllocatorDefault, nil, device, nil, &cache)
        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: width,
            kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferMetalCompatibilityKey as String: true,
            kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any](),
        ]
        var pool: CVPixelBufferPool?
        CVPixelBufferPoolCreate(kCFAllocatorDefault, nil, attributes as CFDictionary, &pool)
        do {
            let library = try device.makeLibrary(source: MotionBlender.shader, options: nil)
            let add = MTLRenderPipelineDescriptor()
            add.vertexFunction = library.makeFunction(name: "blend_vertex")
            add.fragmentFunction = library.makeFunction(name: "blend_add")
            if let color = add.colorAttachments[0] {
                color.pixelFormat = .rgba16Float
                color.isBlendingEnabled = true
                color.sourceRGBBlendFactor = .one
                color.destinationRGBBlendFactor = .one
                color.sourceAlphaBlendFactor = .one
                color.destinationAlphaBlendFactor = .one
            }
            let resolve = MTLRenderPipelineDescriptor()
            resolve.vertexFunction = add.vertexFunction
            resolve.fragmentFunction = library.makeFunction(name: "blend_resolve")
            resolve.colorAttachments[0]?.pixelFormat = MotionBlender.format
            addPipeline = try device.makeRenderPipelineState(descriptor: add)
            resolvePipeline = try device.makeRenderPipelineState(descriptor: resolve)
        } catch {
            log("motion blend unavailable (\(error.localizedDescription)); recording whole frames only")
            return nil
        }
        guard let textureCache = cache, let bufferPool = pool,
              let sum = texture(.rgba16Float, [.renderTarget, .shaderRead]),
              let held = texture(MotionBlender.format, .shaderRead),
              let next = texture(MotionBlender.format, .shaderRead) else {
            log("motion blend unavailable (no textures); recording whole frames only")
            return nil
        }
        self.width = width
        self.height = height
        self.commands = commands
        self.cache = textureCache
        self.pool = bufferPool
        self.sum = sum
        self.held = held
        self.next = next
    }

    private func wrap(_ buffer: CVPixelBuffer, _ usage: MTLTextureUsage) -> (CVMetalTexture, MTLTexture)? {
        var wrapped: CVMetalTexture?
        let attributes = [kCVMetalTextureUsage as String: usage.rawValue] as CFDictionary
        CVMetalTextureCacheCreateTextureFromImage(kCFAllocatorDefault, cache, buffer, attributes,
            MotionBlender.format, width, height, 0, &wrapped)
        guard let image = wrapped, let texture = CVMetalTextureGetTexture(image) else { return nil }
        return (image, texture)
    }

    /// Copies a captured frame in as the arriving one.
    func load(_ buffer: CVPixelBuffer) -> Bool {
        guard CVPixelBufferGetWidth(buffer) == width, CVPixelBufferGetHeight(buffer) == height,
              let (image, texture) = wrap(buffer, .shaderRead),
              let command = commands.makeCommandBuffer(), let blit = command.makeBlitCommandEncoder() else { return false }
        let origin = MTLOrigin(x: 0, y: 0, z: 0)
        blit.copy(from: texture, sourceSlice: 0, sourceLevel: 0, sourceOrigin: origin,
            sourceSize: MTLSize(width: width, height: height, depth: 1),
            to: next, destinationSlice: 0, destinationLevel: 0, destinationOrigin: origin)
        blit.endEncoding()
        colorTags = CVBufferCopyAttachments(buffer, .shouldPropagate)
        command.addCompletedHandler { _ in _ = image } // the capture buffer stays alive until it is read
        command.commit()
        return true
    }

    /// The arriving frame becomes the held one.
    func swap() {
        let old = held
        held = next
        next = old
    }

    func add(held heldWeight: Float, next nextWeight: Float) {
        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = sum
        pass.colorAttachments[0].loadAction = sumStarted ? .load : .clear
        pass.colorAttachments[0].clearColor = MTLClearColor(red: 0, green: 0, blue: 0, alpha: 0)
        pass.colorAttachments[0].storeAction = .store
        guard let command = commands.makeCommandBuffer(),
              let encoder = command.makeRenderCommandEncoder(descriptor: pass) else { return }
        var weight = SIMD2<Float>(heldWeight, nextWeight)
        encoder.setRenderPipelineState(addPipeline)
        encoder.setFragmentTexture(held, index: 0)
        encoder.setFragmentTexture(next, index: 1)
        encoder.setFragmentBytes(&weight, length: MemoryLayout<SIMD2<Float>>.size, index: 0)
        encoder.drawPrimitives(type: .triangle, vertexStart: 0, vertexCount: 3)
        encoder.endEncoding()
        command.commit()
        sumStarted = true
    }

    func discard() { sumStarted = false }

    /// The finished sum as a pixel buffer; nil when the GPU refused.
    func finish() -> CVPixelBuffer? {
        sumStarted = false
        var made: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(kCFAllocatorDefault, pool, &made)
        guard let buffer = made, let (image, texture) = wrap(buffer, .renderTarget),
              let command = commands.makeCommandBuffer() else { return nil }
        if let tags = colorTags { CVBufferSetAttachments(buffer, tags, .shouldPropagate) }
        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = texture
        pass.colorAttachments[0].loadAction = .dontCare
        pass.colorAttachments[0].storeAction = .store
        guard let encoder = command.makeRenderCommandEncoder(descriptor: pass) else { return nil }
        encoder.setRenderPipelineState(resolvePipeline)
        encoder.setFragmentTexture(sum, index: 0)
        encoder.drawPrimitives(type: .triangle, vertexStart: 0, vertexCount: 3)
        encoder.endEncoding()
        command.commit()
        command.waitUntilCompleted() // the writer reads it next
        return withExtendedLifetime(image) { command.status == .completed ? buffer : nil }
    }
}
