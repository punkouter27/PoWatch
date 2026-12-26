using System.Globalization;

namespace PoWatch.Shared.Services;

/// <summary>
/// Structural and proportional facial geometry derived purely from MediaPipe's 478-point 3D mesh:
/// canthal tilt &amp; eye spacing, eyebrow architecture, lip/philtrum ratios, nose geometry &amp; 3D bridge,
/// jawline taper &amp; chin profile, cheekbone height &amp; fWHR, per-zone symmetry, and 3D facial depth.
/// </summary>
public sealed record FaceGeometryProfile(
    double CanthalTiltDeg,
    string CanthalTiltLabel,
    double EyeSpacingRatio,
    string EyeSpacingLabel,
    string EyeShapeLabel,
    string BrowArchLabel,
    string BrowApexLabel,
    double BrowThicknessRatio,
    double BrowGapRatio,
    double LipRatio,
    double LipFullnessRatio,
    string LipFullnessLabel,
    string CupidsBowLabel,
    double PhiltrumToChinRatio,
    double NasalIndex,
    string NoseWidthLabel,
    string NoseBridgeLabel,
    string NoseTipLabel,
    double JawTaperRatio,
    double JawAngleDeg,
    string JawLabel,
    string ChinShapeLabel,
    double Fwhr,
    string CheekboneHeightLabel,
    double MidfaceRatio,
    double EyeSymmetry,
    double BrowSymmetry,
    double NoseSymmetry,
    double MouthSymmetry,
    double JawSymmetry,
    string SmileLiftSide,
    double? FacialDepthScore,
    string? FacialDepthLabel);

/// <summary>
/// Observable colorimetric and styling readings for one face: iris colour &amp; limbal ring, hair colour/length/fringe,
/// facial hair, eyewear, headwear/headphones, colorimetric undertone swatch, and camera lighting balance &amp; glare.
/// </summary>
public sealed record FaceAppearanceReadout(
    string? EyeColorLabel = null,
    string? EyeColorHex = null,
    double? LimbalRingScore = null,
    string? HairColorLabel = null,
    string? HairColorHex = null,
    string? HairLengthLabel = null,
    string? FringeLabel = null,
    string? FacialHairLabel = null,
    string? EyewearLabel = null,
    double? EyewearShare = null,
    string? HeadwearLabel = null,
    string? SkinHex = null,
    string? UndertoneLabel = null,
    double? LightingEvDelta = null,
    string? LightingLabel = null,
    double? GlareShare = null,
    bool StyleModelReady = false);

/// <summary>
/// Dynamic expression and head-motion metrics from MediaPipe's 52 ARKit blendshapes and pose history:
/// Duchenne vs. polite smile, expressiveness score, smirk/wink/brow/lip/cheek quirk counters, and head nods/shakes.
/// </summary>
public sealed record FaceExpressionsReadout(
    string SmileType,
    double? DuchenneSmileShare,
    double? ExpressivenessScore,
    string? ExpressivenessLabel,
    int SmirkCount,
    int WinkCount,
    int BrowRaiseCount,
    int LipPurseCount,
    int CheekPuffCount,
    string? ActiveQuirk,
    int NodCount,
    int ShakeCount,
    string PreferredSideLabel,
    string? ActiveActionUnits = null,
    int ExpressionTransitions = 0,
    int MouthPressCount = 0,
    int NoseSneerCount = 0,
    double? ExpressionVelocity = null);

/// <summary>Multi-person facing and shared-smile synchronization metrics when 2+ faces are in frame.</summary>
public sealed record FaceSocialReadout(
    string FacingLabel,
    double? SharedSmileShare,
    int MultiFaceFrames,
    double? MutualGazeShare = null);

/// <summary>Parsed raw pixel/heuristic appearance sample emitted every 500 ms by face-overlay.js.</summary>
public readonly record struct FaceAppearanceSample(
    string? EyeColorLabel,
    string? EyeColorHex,
    double? LimbalRingScore,
    string? HairColorLabel,
    string? HairColorHex,
    string? HairLengthHint,
    string? FringeHint,
    string? SkinHex,
    string? UndertoneLabel,
    double? LightingEvDelta,
    string? LightingLabel,
    double? GlareShare,
    string? FacialHairHint,
    string? EyewearHint,
    string? HeadwearHint);

/// <summary>
/// Computes all 20 observable facial feature, colorimetric, and style metrics from MediaPipe 478-point 3D
/// landmarks, video patch samples, and optional zero-shot CLIP style probabilities.
/// </summary>
public static class FaceFeatures
{
    public const int AppearanceStride = 20;
    public const int StyleVectorLength = 19;

    public static readonly string[] EyewearClasses = ["None", "Glasses", "Sunglasses"];
    public static readonly string[] FacialHairClasses = ["Clean-shaven", "Stubble", "Mustache", "Goatee", "Beard"];
    public static readonly string[] HeadwearClasses = ["None", "Hat", "Cap", "Hood", "Headphones"];
    public static readonly string[] HairLengthClasses = ["Short", "Medium", "Long", "Bald"];
    public static readonly string[] FringeClasses = ["Clear forehead", "Bangs"];

    // MediaPipe 478 indices
    private const int Forehead = 10, Glabella = 9, NoseBridgeTop = 168, NoseBridgeUpper = 197, NoseBridgeLower = 5;
    private const int NoseTip = 1, NoseBase = 2, NoseWingL = 98, NoseWingR = 327;
    private const int CheekL = 234, CheekR = 454, CheekMidL = 50, CheekMidR = 280;
    private const int JawL = 172, JawR = 397, Chin = 152, ChinL = 148, ChinR = 377;
    private const int EyeLOuter = 33, EyeLInner = 133, EyeLTop = 159, EyeLBottom = 145;
    private const int EyeRInner = 362, EyeROuter = 263, EyeRTop = 386, EyeRBottom = 374;
    private const int IrisL = 468, IrisR = 473;
    private const int MouthL = 61, MouthR = 291, UpperLipTop = 0, UpperLipPeakL = 37, UpperLipPeakR = 267;
    private const int UpperLipInner = 13, LowerLipInner = 14, LowerLipBottom = 17;

    // Upper and lower brow chains (left = subject right, right = subject left)
    private static readonly int[] BrowLUpper = [70, 63, 105, 66, 107];
    private static readonly int[] BrowLLower = [46, 53, 52, 65, 55];
    private static readonly int[] BrowRUpper = [336, 296, 334, 293, 300];
    private static readonly int[] BrowRLower = [285, 295, 282, 283, 276];

    // Mirrored landmark pairs grouped by facial zone for per-zone symmetry breakdown
    private static readonly (int L, int R)[] EyePairs = [(33, 263), (133, 362), (159, 386), (145, 374), (160, 387), (144, 373)];
    private static readonly (int L, int R)[] BrowPairs = [(70, 300), (63, 293), (105, 334), (66, 296), (107, 336)];
    private static readonly (int L, int R)[] NosePairs = [(98, 327), (49, 279), (129, 358)];
    private static readonly (int L, int R)[] MouthPairs = [(61, 291), (37, 267), (39, 269), (84, 314), (181, 405)];
    private static readonly (int L, int R)[] JawPairs = [(234, 454), (93, 323), (58, 288), (172, 397), (136, 365), (149, 378), (148, 377)];

    /// <summary>
    /// Computes all 8 geometric/structural feature groups from one face's 478-point mesh and optional
    /// 478-point z-depth array. Returns null when the mesh is incomplete or degenerate.
    /// </summary>
    public static FaceGeometryProfile? AnalyzeGeometry(
        IReadOnlyList<double> meshes,
        int offset,
        IReadOnlyList<double>? depths = null,
        int depthOffset = 0,
        double smileScore = 0)
    {
        if (offset < 0 || offset + FaceReadings.MeshValues > meshes.Count) return null;

        double RawX(int pt) => meshes[offset + (pt * 2)];
        double RawY(int pt) => meshes[offset + (pt * 2) + 1];

        if ((RawX(Forehead) == 0 && RawY(Forehead) == 0) || (RawX(IrisL) == 0 && RawY(IrisL) == 0)) return null;

        var faceW = double.Hypot(RawX(CheekR) - RawX(CheekL), RawY(CheekR) - RawY(CheekL));
        var faceH = double.Hypot(RawX(Chin) - RawX(Forehead), RawY(Chin) - RawY(Forehead));
        if (!double.IsFinite(faceW) || !double.IsFinite(faceH) || faceW < FaceGeometry.MinFaceWidth || faceH <= 1e-4)
            return null;

        // Roll-align against the cheek/midline axes (NOT the eye-corner line, which would erase canthal tilt!).
        var cheekRoll = Math.Atan2(RawY(CheekR) - RawY(CheekL), RawX(CheekR) - RawX(CheekL));
        var vertRoll = Math.Atan2(RawY(Chin) - RawY(Forehead), RawX(Chin) - RawX(Forehead)) - (Math.PI * 0.5);
        var roll = (cheekRoll + vertRoll) * 0.5;
        var cx = (RawX(CheekL) + RawX(CheekR)) * 0.5;
        var cy = (RawY(Forehead) + RawY(Chin)) * 0.5;
        var cos = Math.Cos(-roll);
        var sin = Math.Sin(-roll);

        double X(int pt)
        {
            var dx = RawX(pt) - cx;
            var dy = RawY(pt) - cy;
            return cx + (dx * cos) - (dy * sin);
        }

        double Y(int pt)
        {
            var dx = RawX(pt) - cx;
            var dy = RawY(pt) - cy;
            return cy + (dx * sin) + (dy * cos);
        }

        double Dist(int a, int b) => double.Hypot(X(a) - X(b), Y(a) - Y(b));

        var hasDepth = depths is not null && depthOffset >= 0 && depthOffset + MediaPipeFace.MeshPoints <= depths.Count;
        double Z(int pt) => hasDepth ? depths![depthOffset + pt] : 0;
        if (hasDepth)
        {
            var zSpread = Math.Abs(Z(NoseTip) - Z(CheekL)) + Math.Abs(Z(NoseTip) - Z(CheekR));
            if (!double.IsFinite(zSpread) || zSpread < 1e-6) hasDepth = false;
        }

        // 1. Eye geometry & canthal tilt
        var eyeWL = Math.Max(1e-4, Math.Abs(X(EyeLInner) - X(EyeLOuter)));
        var eyeWR = Math.Max(1e-4, Math.Abs(X(EyeROuter) - X(EyeRInner)));
        var avgEyeW = (eyeWL + eyeWR) * 0.5;
        var tiltL = Math.Atan2(Y(EyeLInner) - Y(EyeLOuter), eyeWL) * (180.0 / Math.PI);
        var tiltR = Math.Atan2(Y(EyeRInner) - Y(EyeROuter), eyeWR) * (180.0 / Math.PI);
        var canthalTiltDeg = Math.Clamp((tiltL + tiltR) * 0.5, -20, 20);
        var canthalLabel = canthalTiltDeg > 2.5 ? "Positive" : canthalTiltDeg < -2.0 ? "Negative" : "Neutral";

        var eyeSpacingRatio = Dist(EyeLInner, EyeRInner) / avgEyeW;
        var eyeSpacingLabel = eyeSpacingRatio < 0.90 ? "Close-set" : eyeSpacingRatio > 1.15 ? "Wide-set" : "Balanced";

        var earL = Dist(EyeLTop, EyeLBottom) / eyeWL;
        var earR = Dist(EyeRTop, EyeRBottom) / eyeWR;
        var ear = (earL + earR) * 0.5;
        var lidBrowGap = (((Y(EyeLTop) - Y(105)) + (Y(EyeRTop) - Y(334))) * 0.5) / faceH;
        var eyeShapeLabel = ear >= 0.31 ? "Round" : lidBrowGap < 0.055 ? "Hooded" : "Almond";

        // 2. Eyebrow architecture
        var (archL, apexL, thickL) = MeasureBrow(BrowLUpper, BrowLLower, X, Y, faceH, outerFirst: true);
        var (archR, apexR, thickR) = MeasureBrow(BrowRUpper, BrowRLower, X, Y, faceH, outerFirst: false);
        var archLift = (archL + archR) * 0.5;
        var apexPos = (apexL + apexR) * 0.5; // 0 = inner, 1 = outer
        var browThickness = (thickL + thickR) * 0.5;
        var browGapRatio = Dist(107, 336) / avgEyeW;
        var browArchLabel = archLift < 0.085
            ? "Straight"
            : archLift >= 0.16
                ? "High arch"
                : apexPos is >= 0.42 and <= 0.58 ? "Rounded" : "Soft arch";
        var browApexLabel = apexPos > 0.60 ? "Outer third" : apexPos < 0.40 ? "Inner" : "Centered";

        // 3. Lip proportions & philtrum
        var mouthW = Math.Max(1e-4, Dist(MouthL, MouthR));
        var upperLipH = Math.Max(1e-4, Y(UpperLipInner) - Y(UpperLipTop));
        var lowerLipH = Math.Max(1e-4, Y(LowerLipBottom) - Y(LowerLipInner));
        var lipRatio = Math.Clamp(upperLipH / lowerLipH, 0.2, 3.0);
        var lipFullness = (upperLipH + lowerLipH) / mouthW;
        var lipFullnessLabel = lipFullness >= 0.34 ? "Full" : lipFullness <= 0.22 ? "Thin" : "Balanced";
        var peaksY = (Y(UpperLipPeakL) + Y(UpperLipPeakR)) * 0.5;
        var cupidsDepth = (Y(UpperLipTop) - peaksY) / upperLipH;
        var cupidsBowLabel = cupidsDepth >= 0.14 ? "Defined" : "Soft";
        var philtrum = Math.Max(1e-4, Y(UpperLipTop) - Y(NoseBase));
        var chinSpan = Math.Max(1e-4, Y(Chin) - Y(LowerLipBottom));
        var philtrumToChin = Math.Clamp(philtrum / chinSpan, 0.1, 2.0);

        // 4. Nose geometry & 3D bridge
        var noseLen = Math.Max(1e-4, Dist(NoseBridgeTop, NoseBase));
        var noseW = Dist(NoseWingL, NoseWingR);
        var nasalIndex = Math.Clamp(noseW / noseLen, 0.3, 1.5);
        var noseWidthLabel = nasalIndex < 0.62 ? "Narrow" : nasalIndex > 0.78 ? "Broad" : "Medium";

        var noseBridgeLabel = "Straight";
        var noseTipLabel = "Straight";
        if (hasDepth)
        {
            var bridgeProj = (Z(NoseBridgeTop) - Z(NoseTip)) / faceW;
            var midBridgeZ = (Z(NoseBridgeUpper) + Z(NoseBridgeLower)) * 0.5;
            var expectedMidZ = (Z(NoseBridgeTop) + Z(NoseTip)) * 0.5;
            var bump = (expectedMidZ - midBridgeZ) / faceW;
            noseBridgeLabel = bridgeProj > 0.14 || bump > 0.015
                ? "Prominent"
                : bridgeProj < 0.07 ? "Flat" : "Straight";
            var tipLift = (Y(NoseBase) - Y(NoseTip)) / noseLen;
            noseTipLabel = tipLift > 0.14 ? "Upturned" : tipLift < 0.05 ? "Downturned" : "Straight";
        }
        else
        {
            var tipLift = (Y(NoseBase) - Y(NoseTip)) / noseLen;
            noseTipLabel = tipLift > 0.14 ? "Upturned" : tipLift < 0.05 ? "Downturned" : "Straight";
        }

        // 5. Jawline taper & chin profile
        var jawW = Dist(JawL, JawR);
        var jawTaper = Math.Clamp(jawW / faceW, 0.4, 1.2);
        var jawAngleL = CornerAngleDeg(X(CheekL), Y(CheekL), X(JawL), Y(JawL), X(Chin), Y(Chin));
        var jawAngleR = CornerAngleDeg(X(CheekR), Y(CheekR), X(JawR), Y(JawR), X(Chin), Y(Chin));
        var jawAngle = (jawAngleL + jawAngleR) * 0.5;
        var jawLabel = jawAngle < 132 ? "Angular" : jawAngle > 144 ? "Soft" : "Balanced";
        var chinWidthRatio = Dist(ChinL, ChinR) / faceW;
        var chinShapeLabel = chinWidthRatio < 0.24 ? "Pointed" : chinWidthRatio > 0.33 ? "Square" : "Rounded";

        // 6. Cheekbone height & midface proportions
        var browMidY = (Y(105) + Y(334)) * 0.5;
        var upperFaceH = Math.Max(1e-4, Y(UpperLipTop) - browMidY);
        var fwhr = Math.Clamp(faceW / upperFaceH, 1.0, 2.8);
        var eyeMidY = (Y(EyeLOuter) + Y(EyeROuter)) * 0.5;
        var cheekMidY = (Y(CheekL) + Y(CheekR)) * 0.5;
        var cheekPos = (cheekMidY - eyeMidY) / Math.Max(1e-4, Y(NoseBase) - eyeMidY);
        var cheekHeightLabel = cheekPos < 0.38 ? "High" : cheekPos > 0.62 ? "Low" : "Mid";
        var ipd = Dist(IrisL, IrisR);
        var midfaceH = Math.Max(1e-4, Y(UpperLipTop) - eyeMidY);
        var midfaceRatio = Math.Clamp(ipd / midfaceH, 0.5, 1.8);

        // 7. Per-zone asymmetry breakdown
        var midlineX = (X(Chin) + X(Glabella)) * 0.5;
        var eyeSym = ZoneSymmetry(EyePairs, X, Y, midlineX, faceW);
        var browSym = ZoneSymmetry(BrowPairs, X, Y, midlineX, faceW);
        var noseSym = ZoneSymmetry(NosePairs, X, Y, midlineX, faceW);
        var mouthSym = ZoneSymmetry(MouthPairs, X, Y, midlineX, faceW);
        var jawSym = ZoneSymmetry(JawPairs, X, Y, midlineX, faceW);
        var cornerDelta = (Y(MouthR) - Y(MouthL)) / faceH; // positive = MouthL higher in image
        var smileLiftSide = smileScore < 20 || Math.Abs(cornerDelta) < 0.008
            ? "Even"
            : cornerDelta > 0 ? "Right higher" : "Left higher";

        // 8. 3D Facial depth / convexity
        double? depthScore = null;
        string? depthLabel = null;
        if (hasDepth)
        {
            var outerZ = (Z(CheekL) + Z(CheekR)) * 0.5;
            var noseDepth = Math.Max(0, (outerZ - Z(NoseTip)) / faceW);
            var browDepth = Math.Max(0, (outerZ - Z(Glabella)) / faceW);
            var cheekDepth = Math.Max(0, (outerZ - ((Z(CheekMidL) + Z(CheekMidR)) * 0.5)) / faceW);
            var chinDepth = Math.Max(0, (outerZ - Z(Chin)) / faceW);
            var composite = (noseDepth * 0.40) + (browDepth * 0.25) + (cheekDepth * 0.20) + (chinDepth * 0.15);
            var scaled = Math.Clamp((composite - 0.12) / 0.26, 0, 1) * 100.0;
            depthScore = Math.Round(scaled, 0);
            depthLabel = scaled >= 65 ? "Sculpted" : scaled <= 35 ? "Flat" : "Balanced";
        }

        return new FaceGeometryProfile(
            Math.Round(canthalTiltDeg, 1),
            canthalLabel,
            Math.Round(eyeSpacingRatio, 2),
            eyeSpacingLabel,
            eyeShapeLabel,
            browArchLabel,
            browApexLabel,
            Math.Round(browThickness, 3),
            Math.Round(browGapRatio, 2),
            Math.Round(lipRatio, 2),
            Math.Round(lipFullness, 2),
            lipFullnessLabel,
            cupidsBowLabel,
            Math.Round(philtrumToChin, 2),
            Math.Round(nasalIndex, 2),
            noseWidthLabel,
            noseBridgeLabel,
            noseTipLabel,
            Math.Round(jawTaper, 2),
            Math.Round(jawAngle, 0),
            jawLabel,
            chinShapeLabel,
            Math.Round(fwhr, 2),
            cheekHeightLabel,
            Math.Round(midfaceRatio, 2),
            Math.Round(eyeSym, 3),
            Math.Round(browSym, 3),
            Math.Round(noseSym, 3),
            Math.Round(mouthSym, 3),
            Math.Round(jawSym, 3),
            smileLiftSide,
            depthScore,
            depthLabel);
    }

    /// <summary>
    /// Parses one face's 20-value pixel appearance array from face-overlay.js into iris colour,
    /// hair colour/length/fringe, colorimetric skin swatch &amp; undertone, lighting balance/glare, and
    /// heuristic fallback labels for facial hair, eyewear, and headwear.
    /// </summary>
    public static FaceAppearanceSample? AnalyzeAppearance(IReadOnlyList<double> values, int offset)
    {
        if (offset < 0 || offset + AppearanceStride > values.Count) return null;
        double V(int i) => values[offset + i];

        string? eyeLabel = null, eyeHex = null;
        double? limbal = null;
        if (ValidRgb(V(0), V(1), V(2)))
        {
            eyeHex = ToHex(V(0), V(1), V(2));
            eyeLabel = ClassifyEyeColor(V(0), V(1), V(2));
            if (double.IsFinite(V(3)) && V(3) >= 0) limbal = Math.Round(Math.Clamp(V(3) * 100.0, 0, 100), 0);
        }

        string? hairLabel = null, hairHex = null, hairLengthHint = null, fringeHint = null;
        if (ValidRgb(V(4), V(5), V(6)))
        {
            hairHex = ToHex(V(4), V(5), V(6));
            hairLabel = ClassifyHairColor(V(4), V(5), V(6));
            if (double.IsFinite(V(7)) && V(7) >= 0) fringeHint = V(7) >= 0.45 ? "Bangs" : "Clear forehead";
            if (double.IsFinite(V(8)) && V(8) >= 0) hairLengthHint = V(8) >= 0.65 ? "Long" : V(8) >= 0.35 ? "Medium" : "Short";
        }

        string? skinHex = null, undertone = null;
        if (ValidRgb(V(9), V(10), V(11)))
        {
            skinHex = ToHex(V(9), V(10), V(11));
            undertone = ClassifyUndertone(V(9), V(10), V(11));
        }

        double? ev = double.IsFinite(V(12)) && V(12) >= -3.1 ? Math.Round(Math.Clamp(V(12), -3, 3), 2) : null;
        string? lighting = ev is { } d
            ? Math.Abs(d) < 0.25 ? "Even" : d < 0 ? "Left-lit" : "Right-lit"
            : null;
        double? glare = double.IsFinite(V(13)) && V(13) >= 0 ? Math.Round(Math.Clamp(V(13), 0, 1), 3) : null;

        var beard = double.IsFinite(V(14)) && V(14) >= 0 ? V(14) : 0;
        var mustache = double.IsFinite(V(15)) && V(15) >= 0 ? V(15) : 0;
        var facialHairHint = beard >= 0.55
            ? "Beard"
            : beard >= 0.30
                ? "Stubble"
                : mustache >= 0.45 ? "Mustache" : "Clean-shaven";

        var glasses = double.IsFinite(V(16)) && V(16) >= 0 ? V(16) : 0;
        var sunglasses = double.IsFinite(V(17)) && V(17) >= 0 ? V(17) : 0;
        var eyewearHint = sunglasses >= 0.48
            ? "Sunglasses"
            : glasses >= 0.48 ? "Glasses" : "None";

        var hat = double.IsFinite(V(18)) && V(18) >= 0 ? V(18) : 0;
        var headphones = double.IsFinite(V(19)) && V(19) >= 0 ? V(19) : 0;
        var headwearHint = headphones >= 0.45
            ? "Headphones"
            : hat >= 0.52 ? "Hat" : "None";

        return new FaceAppearanceSample(
            eyeLabel, eyeHex, limbal,
            hairLabel, hairHex, hairLengthHint, fringeHint,
            skinHex, undertone,
            ev, lighting, glare,
            facialHairHint, eyewearHint, headwearHint);
    }

    /// <summary>Formats an upper-to-lower lip ratio (e.g. 0.65) into a readable classical pair ("1 : 1.5").</summary>
    public static string FormatLipRatio(double upperToLower)
    {
        if (!double.IsFinite(upperToLower) || upperToLower <= 0.05) return "—";
        var inv = Math.Clamp(1.0 / upperToLower, 0.3, 4.0);
        return string.Create(CultureInfo.InvariantCulture, $"1 : {inv:0.0}");
    }

    private static (double ArchLift, double ApexPos, double Thickness) MeasureBrow(
        int[] upper, int[] lower, Func<int, double> x, Func<int, double> y, double faceH, bool outerFirst)
    {
        var innerIdx = outerFirst ? upper[^1] : upper[0];
        var outerIdx = outerFirst ? upper[0] : upper[^1];
        var ix = x(innerIdx);
        var iy = y(innerIdx);
        var ox = x(outerIdx);
        var oy = y(outerIdx);
        var span = Math.Max(1e-4, double.Hypot(ox - ix, oy - iy));

        var maxLift = 0.0;
        var apex = 0.5;
        for (var i = 1; i < upper.Length - 1; i++)
        {
            var pt = upper[i];
            var t = Math.Clamp(((x(pt) - ix) * (ox - ix) + (y(pt) - iy) * (oy - iy)) / (span * span), 0, 1);
            var chordY = iy + (t * (oy - iy));
            var lift = (chordY - y(pt)) / span;
            if (lift > maxLift)
            {
                maxLift = lift;
                apex = t;
            }
        }

        var thickSum = 0.0;
        for (var i = 0; i < upper.Length; i++)
            thickSum += Math.Max(0, y(lower[i]) - y(upper[i]));
        return (maxLift, apex, (thickSum / upper.Length) / faceH);
    }

    private static double CornerAngleDeg(double ax, double ay, double bx, double by, double cx, double cy)
    {
        var v1x = ax - bx;
        var v1y = ay - by;
        var v2x = cx - bx;
        var v2y = cy - by;
        var denom = double.Hypot(v1x, v1y) * double.Hypot(v2x, v2y);
        if (denom <= 1e-6) return 138;
        var cos = Math.Clamp(((v1x * v2x) + (v1y * v2y)) / denom, -1, 1);
        return Math.Acos(cos) * (180.0 / Math.PI);
    }

    private static double ZoneSymmetry((int L, int R)[] pairs, Func<int, double> x, Func<int, double> y, double axis, double faceW)
    {
        var drift = 0.0;
        foreach (var (left, right) in pairs)
        {
            var across = Math.Abs((x(left) - axis) + (x(right) - axis)) / faceW;
            var down = Math.Abs(y(left) - y(right)) / faceW;
            drift += (across + down) * 0.5;
        }
        return Math.Clamp(1.0 - ((drift / pairs.Length) / FaceGeometry.MaxAsymmetry), 0, 1);
    }

    private static bool ValidRgb(double r, double g, double b) =>
        double.IsFinite(r) && double.IsFinite(g) && double.IsFinite(b) && r >= 0 && g >= 0 && b >= 0;

    private static string ToHex(double r, double g, double b)
    {
        var ri = Math.Clamp((int)Math.Round(r), 0, 255);
        var gi = Math.Clamp((int)Math.Round(g), 0, 255);
        var bi = Math.Clamp((int)Math.Round(b), 0, 255);
        return string.Create(CultureInfo.InvariantCulture, $"#{ri:X2}{gi:X2}{bi:X2}");
    }

    internal static (double H, double S, double V) RgbToHsv(double r, double g, double b)
    {
        var rn = Math.Clamp(r / 255.0, 0, 1);
        var gn = Math.Clamp(g / 255.0, 0, 1);
        var bn = Math.Clamp(b / 255.0, 0, 1);
        var max = Math.Max(rn, Math.Max(gn, bn));
        var min = Math.Min(rn, Math.Min(gn, bn));
        var d = max - min;
        var h = 0.0;
        if (d > 1e-6)
        {
            h = max == rn
                ? 60.0 * (((gn - bn) / d) % 6.0)
                : max == gn
                    ? 60.0 * (((bn - rn) / d) + 2.0)
                    : 60.0 * (((rn - gn) / d) + 4.0);
            if (h < 0) h += 360.0;
        }
        var s = max > 1e-6 ? d / max : 0;
        return (h, s, max);
    }

    internal static (double L, double A, double B) RgbToLab(double r, double g, double b)
    {
        static double Linear(double c)
        {
            var v = Math.Clamp(c / 255.0, 0, 1);
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : (7.787 * t) + (16.0 / 116.0);

        var rl = Linear(r);
        var gl = Linear(g);
        var bl = Linear(b);
        var x = ((rl * 0.4124) + (gl * 0.3576) + (bl * 0.1805)) / 0.95047;
        var y = (rl * 0.2126) + (gl * 0.7152) + (bl * 0.0722);
        var z = ((rl * 0.0193) + (gl * 0.1192) + (bl * 0.9505)) / 1.08883;
        var fx = F(x);
        var fy = F(y);
        var fz = F(z);
        return ((116.0 * fy) - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    internal static string ClassifyEyeColor(double r, double g, double b)
    {
        var (h, s, v) = RgbToHsv(r, g, b);
        if (s < 0.14) return v < 0.32 ? "Brown" : "Gray";
        if (h is >= 175 and <= 260) return "Blue";
        if (h is >= 80 and < 175) return "Green";
        if (h is >= 42 and < 80) return v > 0.48 ? "Amber" : "Hazel";
        if (h is >= 25 and < 42 && v > 0.42 && g > b * 1.15) return "Hazel";
        return "Brown";
    }

    internal static string ClassifyHairColor(double r, double g, double b)
    {
        var (h, s, v) = RgbToHsv(r, g, b);
        if (v < 0.18) return "Black";
        if (s < 0.12 && v >= 0.45) return "Gray";
        if (h is < 22 or > 345 && s >= 0.32 && v >= 0.28) return "Red";
        if (v >= 0.52 && h is >= 22 and <= 60) return "Blonde";
        return v < 0.34 ? "Dark brown" : "Brown";
    }

    internal static string ClassifyUndertone(double r, double g, double b)
    {
        var (_, a, labB) = RgbToLab(r, g, b);
        var warmth = labB - (a * 0.65);
        return warmth >= 7.0 ? "Warm" : warmth <= 1.5 ? "Cool" : "Neutral";
    }
}
