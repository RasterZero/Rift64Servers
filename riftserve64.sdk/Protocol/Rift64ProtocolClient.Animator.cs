namespace RiftServe64.Sdk.Protocol;

/// <summary>
/// Control action for a local animator slot (Action subcommand <c>'A'</c>).
/// </summary>
public enum AnimatorAction : byte
{
    /// <summary>Stop selected slots; preserve current frame and last-written output.</summary>
    Stop = 0,
    /// <summary>Reset to frame 0, emit the first frame immediately, and run.</summary>
    Start = 1,
    /// <summary>
    /// Seek to a specific frame, draw it once, and leave the slot stopped
    /// (client V1.2+; formerly a dead <c>Restart</c> alias of <see cref="Start"/>).
    /// Carries a trailing frame argument on the wire — send it via
    /// <see cref="Rift64ProtocolClient.GotoAnimatorFrameAsync"/>, not
    /// <see cref="Rift64ProtocolClient.ControlAnimatorsAsync"/>.
    /// </summary>
    Goto = 2,
    /// <summary>Stop advancement but preserve all counters.</summary>
    Pause = 3,
    /// <summary>Continue from preserved counters.</summary>
    Resume = 4
}

public sealed partial class Rift64ProtocolClient
{
    // Top-level command byte for the unified local-animator family. A single
    // opcode dispatches three subcommands (Configure/Action/Stop-all), mirroring
    // the SoundBridge 'A' family, to conserve the command registry. '#' (0x23)
    // is unused elsewhere in the registry and, being a symbol, has no
    // case-folding ambiguity with the audio 'A' / ACK 'A' byte.
    private const byte CommandAnimator = (byte)'#';

    private const byte AnimatorSubConfigure = (byte)'C';
    private const byte AnimatorSubAction = (byte)'A';
    private const byte AnimatorSubStopAll = (byte)'Z';

    /// <summary>
    /// Configures one local animator slot and leaves it <b>stopped</b>. Each tick
    /// of a running slot copies <paramref name="blockLength"/> bytes from a running
    /// source pointer to <paramref name="targetAddress"/> and advances the source
    /// by <paramref name="blockLength"/> (wrapping to <paramref name="sourceBaseAddress"/>
    /// on each loop). <paramref name="blockLength"/> selects the behaviour:
    /// <list type="bullet">
    /// <item><c>1</c> — single-byte write: colour/register/SID cycling, or sprite
    /// pointer animation (target = <c>$xxF8 + spriteId</c>, source = a table of
    /// sprite block numbers).</item>
    /// <item><c>8</c> — character glyph copy (target = <c>charsetBase + code*8</c>,
    /// source frames may live anywhere in the 64K map, even outside the VIC bank).</item>
    /// <item><c>64</c> — sprite-frame copy (only when frames exceed what fits
    /// resident in the bank; sprites otherwise animate by pointer with
    /// <c>blockLength = 1</c>).</item>
    /// </list>
    /// Configuration does not start the slot and emits no frame until
    /// <see cref="StartAnimatorsAsync"/> (or <see cref="ControlAnimatorsAsync"/>
    /// with <see cref="AnimatorAction.Start"/>) is sent. Returns the client's
    /// ACK (<c>true</c>) / NAK (<c>false</c>), or <c>null</c> on timeout.
    /// </summary>
    public Task<bool?> ConfigureAnimatorAsync(
        byte slot,
        byte loops,
        ushort targetAddress,
        ushort sourceBaseAddress,
        byte blockLength,
        byte totalFrames,
        byte frameDelay,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (slot > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), "Animator slot must be 0..15.");
        }
        if (blockLength == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockLength), "Block length must be 1..255.");
        }
        if (totalFrames == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalFrames), "Total frames must be 1..255.");
        }
        if (frameDelay == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameDelay), "Frame delay must be 1..255 ticks.");
        }

        // Last source byte read = sourceBase + totalFrames*blockLength - 1; it must
        // stay within the 16-bit address space (mirrors the client-side check).
        var lastSourceByte = sourceBaseAddress + totalFrames * blockLength - 1;
        if (lastSourceByte > 0xFFFF)
        {
            throw new ArgumentException(
                "Animation source range (sourceBase + totalFrames*blockLength) exceeds $FFFF.",
                nameof(sourceBaseAddress));
        }

        var args = new byte[9];
        args[0] = slot;
        args[1] = loops;
        args[2] = (byte)(targetAddress & 0xFF);
        args[3] = (byte)(targetAddress >> 8);
        args[4] = (byte)(sourceBaseAddress & 0xFF);
        args[5] = (byte)(sourceBaseAddress >> 8);
        args[6] = blockLength;
        args[7] = totalFrames;
        args[8] = frameDelay;

        return SendAnimatorCommandAsync(AnimatorSubConfigure, args, ResolveTimeout(timeout), cancellationToken);
    }

    /// <summary>
    /// Applies an <see cref="AnimatorAction"/> to the slots selected by
    /// <paramref name="slotMask"/> (bit <c>n</c> = slot <c>n</c>, 0..15). Returns
    /// the client's ACK/NAK, or <c>null</c> on timeout.
    /// <see cref="AnimatorAction.Goto"/> carries a trailing frame argument and must
    /// be sent through <see cref="GotoAnimatorFrameAsync"/> instead.
    /// </summary>
    public Task<bool?> ControlAnimatorsAsync(
        AnimatorAction action,
        ushort slotMask,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (action == AnimatorAction.Goto)
        {
            // Goto appends a 4th wire byte (the target frame); sending it without
            // one would leave the client blocked reading the missing argument.
            throw new ArgumentException(
                "AnimatorAction.Goto requires a target frame; use GotoAnimatorFrameAsync.",
                nameof(action));
        }

        var args = new byte[3];
        args[0] = (byte)action;
        args[1] = (byte)(slotMask & 0xFF);
        args[2] = (byte)(slotMask >> 8);

        return SendAnimatorCommandAsync(AnimatorSubAction, args, ResolveTimeout(timeout), cancellationToken);
    }

    /// <summary>
    /// Seeks the configured slots selected by <paramref name="slotMask"/> to
    /// <paramref name="frame"/> (0-based; the client clamps to the slot's last
    /// frame), draws that frame once, and leaves them <b>stopped</b> — the
    /// "settle on a rest pose" primitive that <see cref="StartAnimatorsAsync"/>
    /// (reset to frame 0 and run) and <see cref="StopAnimatorsAsync"/> (freeze
    /// wherever the tick landed) cannot express. Unconfigured slots are ignored.
    /// A later Start/Resume stays coherent (the source pointer is repositioned).
    /// Requires client V1.2+ (action 2 was previously a no-op alias of Start).
    /// </summary>
    public Task<bool?> GotoAnimatorFrameAsync(
        ushort slotMask,
        byte frame,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        var args = new byte[4];
        args[0] = (byte)AnimatorAction.Goto;
        args[1] = (byte)(slotMask & 0xFF);
        args[2] = (byte)(slotMask >> 8);
        args[3] = frame;

        return SendAnimatorCommandAsync(AnimatorSubAction, args, ResolveTimeout(timeout), cancellationToken);
    }

    /// <summary>
    /// Starts the slots selected by <paramref name="slotMask"/> (reset to frame 0,
    /// first frame emitted immediately).
    /// </summary>
    public Task<bool?> StartAnimatorsAsync(
        ushort slotMask,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default) =>
        ControlAnimatorsAsync(AnimatorAction.Start, slotMask, timeout, cancellationToken);

    /// <summary>
    /// Stops the slots selected by <paramref name="slotMask"/>, preserving their
    /// currently visible output.
    /// </summary>
    public Task<bool?> StopAnimatorsAsync(
        ushort slotMask,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default) =>
        ControlAnimatorsAsync(AnimatorAction.Stop, slotMask, timeout, cancellationToken);

    /// <summary>
    /// Stops all 16 animator slots and clears their running/paused state, leaving
    /// configurations and the currently visible target values intact. The session
    /// cleanup path should call this before restoring VIC/SID state so the animator
    /// interrupt stops writing target memory.
    /// </summary>
    public Task<bool?> StopAllAnimatorsAsync(
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default) =>
        SendAnimatorCommandAsync(AnimatorSubStopAll, ReadOnlyMemory<byte>.Empty, ResolveTimeout(timeout), cancellationToken);

    /// <summary>
    /// Convenience wrapper that animates a hardware sprite by cycling its pointer
    /// byte (<c>blockLength = 1</c>, no per-frame bitmap copy). The pointer table
    /// is derived from <paramref name="screenAddress"/> (<c>+ $03F8 + spriteId</c>,
    /// matching <see cref="VicLayout.SpritePointerTableAddress"/>);
    /// <paramref name="blockNumberTableAddress"/> points at a table of sprite block
    /// numbers (one byte per frame), which may be non-contiguous. Sprite frame
    /// bitmaps must already be uploaded to those blocks in the active VIC bank.
    /// </summary>
    public Task<bool?> ConfigureSpritePointerAnimationAsync(
        byte slot,
        byte spriteId,
        ushort screenAddress,
        ushort blockNumberTableAddress,
        byte totalFrames,
        byte frameDelay,
        byte loops = 0,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (spriteId > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(spriteId), "Sprite id must be 0..7.");
        }

        var pointerAddress = (ushort)(screenAddress + 0x03F8 + spriteId);
        return ConfigureAnimatorAsync(
            slot,
            loops,
            pointerAddress,
            blockNumberTableAddress,
            blockLength: 1,
            totalFrames,
            frameDelay,
            timeout,
            cancellationToken);
    }

    /// <summary>
    /// Convenience wrapper that animates a single character glyph by copying 8
    /// bytes per frame into its charset cell (<c>blockLength = 8</c>, target =
    /// <paramref name="charsetBase"/> <c>+ screenCode*8</c>). The frame strip at
    /// <paramref name="frameStripAddress"/> (8 bytes per frame) may live anywhere
    /// in the 64K map, including outside the active VIC bank — this is what lets a
    /// single glyph stream through more frames than the bank could hold resident.
    /// </summary>
    public Task<bool?> ConfigureGlyphAnimationAsync(
        byte slot,
        ushort charsetBase,
        byte screenCode,
        ushort frameStripAddress,
        byte totalFrames,
        byte frameDelay,
        byte loops = 0,
        TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        var glyphAddress = (ushort)(charsetBase + screenCode * 8);
        return ConfigureAnimatorAsync(
            slot,
            loops,
            glyphAddress,
            frameStripAddress,
            blockLength: 8,
            totalFrames,
            frameDelay,
            timeout,
            cancellationToken);
    }

    private async Task<bool?> SendAnimatorCommandAsync(
        byte subcommand,
        ReadOnlyMemory<byte> args,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        // Wire layout matches every other command: a subcommand byte followed by
        // each argument byte encoded as two ASCII-hex characters.
        var payload = new byte[1 + args.Length * 2];
        payload[0] = subcommand;
        for (var i = 0; i < args.Length; i++)
        {
            EncodeHexByte(args.Span[i], payload.AsSpan(1 + i * 2, 2));
        }

        await SendCommandAsync(CommandAnimator, payload, cancellationToken).ConfigureAwait(false);
        return await WaitForAckAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    private TimeSpan ResolveTimeout(TimeSpan timeout) =>
        timeout == default ? DefaultAckTimeout : timeout;
}
