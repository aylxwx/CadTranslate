namespace CadTranslate;

/// <summary>
/// 国标（GB）/ 美标（US / AIA-NCS）/ 欧标（EU / Eurocode-BS-ISO）三标准提示词规范配置（零 AutoCAD 依赖）：
/// - 针对“中文图转美/欧标图”与“美/欧标图汉化”两大核心场景提供精确的术语体系、缩写习惯、拼写与楼层语义规则；
/// - 强制执行工程安全红线：严禁擅自换算尺寸单位、篡改材料强度等级或替换引用规范代号。
/// </summary>
public static class DrawingStandardProfiles
{
    public const string SafetyRedlinePrompt =
        "ENGINEERING SAFETY REDLINE (MANDATORY): " +
        "NEVER convert or recalculate numeric values or units (e.g., never convert mm to ft-in, never convert 12'-6\" to mm, never convert kPa to psi). " +
        "NEVER alter concrete/rebar/steel grades or member designations (keep C30, C30/37, HRB400, B500B, Q355B, 4,000 psi, #4, DN150, KL1(2) verbatim). " +
        "NEVER replace referenced standard/code identifiers (keep GB 50016, JGJ 3, 22G101, EN 1992-1-1, BS 8666, ACI 318, IBC, NFPA 13 verbatim).";

    public static string BuildStandardInstruction(
        string? drawingStandard,
        string sourceLanguage,
        string targetLanguage,
        bool usUppercaseStyle = true)
    {
        var std = DrawingStandards.Normalize(drawingStandard);
        var src = (sourceLanguage ?? string.Empty).Trim().ToLowerInvariant();
        var dst = (targetLanguage ?? string.Empty).Trim().ToLowerInvariant();

        if (dst == "en")
        {
            return std switch
            {
                DrawingStandards.Us => BuildToUsEnglishPrompt(usUppercaseStyle),
                DrawingStandards.Eu => BuildToEuEnglishPrompt(),
                _ => BuildToGbEnglishPrompt()
            };
        }

        if (dst == "zh")
        {
            return std switch
            {
                DrawingStandards.Us => BuildFromUsToChinesePrompt(),
                DrawingStandards.Eu => BuildFromEuToChinesePrompt(),
                _ => BuildToGbChinesePrompt(src)
            };
        }

        return std switch
        {
            DrawingStandards.Us =>
                "DRAWING STANDARD: US Construction Standards (AIA / NCS / IBC / ACI / ASHRAE). Use US engineering conventions and floor numbering (1st Floor = ground level). " +
                SafetyRedlinePrompt,
            DrawingStandards.Eu =>
                "DRAWING STANDARD: European / ISO Construction Standards (Eurocode / ISO 128 / BS 1192). Use European engineering conventions and floor numbering (Ground Floor = 1st level, 1st Floor = 2nd level). " +
                SafetyRedlinePrompt,
            _ =>
                "DRAWING STANDARD: Chinese National Standard (GB/T 50001) engineering terminology. " +
                SafetyRedlinePrompt
        };
    }

    private static string BuildToUsEnglishPrompt(bool usUppercaseStyle)
    {
        var caseRule = usUppercaseStyle
            ? "TYPOGRAPHY: Follow US National CAD Standard (NCS) ALL CAPS lettering for drawing labels, callouts, schedules, and notes, while keeping SI/unit symbols in exact legal casing (mm, cm, m, m², m³, kN, kPa, MPa, kW, kVA, Hz, dB, L/s, m³/h, kg, pH, psi, ksi, f'c)."
            : "TYPOGRAPHY: Use clean Title Case for labels/titles and Sentence Case for general notes; keep standard NCS abbreviations uppercase.";

        return
            "DRAWING STANDARD: US Construction Standards (AIA / National CAD Standard NCS / IBC / ACI / AISC / ASHRAE / NFPA). " +
            "SPELLING & TERMINOLOGY: Use strict American English spelling (center, meter, color, aluminum, vapor, fiber, gray, stairwell, catalog) and authentic US AEC terms: " +
            "Elevator (not Lift), Restroom / Toilet (not WC), Gypsum Board / GWB (not Plasterboard), Panelboard (not Distribution Board), Receptacle (not Socket Outlet), Grounding (not Earthing), " +
            "Sidewalk (not Footpath), Stormwater / Sanitary Sewer (not Surface/Foul Water), Standpipe / Fire Sprinkler, Egress / Fire-Rated, Cast-in-Place Concrete (CIP), Concrete Masonry Unit (CMU), Grade Beam, Footing, Shear Wall. " +
            "ABBREVIATIONS: For compact tags, callouts, schedules, and title blocks, prefer clean NCS shorthand without internal periods: TYP, VIF, UNO, NTS, AFF, FFE, TOC, TOS, BOF, FOC, OC, EW, T&B, CJ, EJ, GWB, CMU, CIP, RO, SIM, OPP, EQ, NIC, CL. For full DesignNoteParagraph sentences, keep concise imperative US blueprint prose. " +
            "REBAR NOTATION (ACI 315 / NCS): Always keep universal diameter symbol %%c (never TSSD %%130-%%135) and NEVER use '@' for bar spacing; use '-200 O.C.' (e.g., %%c12-200 O.C., %%c8-100/200 O.C. (2-LEG), 4-%%c22, T&B E.W., BOT., TOP, STIRRUPS, TIES). Never convert metric mm bar diameters to imperial #4/#5 sizes. " +
            "FLOOR NUMBERING: Use US floor numbering (首层/一层 -> 1ST FLOOR or 1F; 二层 -> 2ND FLOOR or 2F; 地下一层 -> BASEMENT 1 or B1). " +
            caseRule + " " +
            "PUNCTUATION: Use clean ASCII English punctuation only (never leave Chinese full-width punctuation ，。；：（）). " +
            SafetyRedlinePrompt;
    }

    private static string BuildToEuEnglishPrompt()
    {
        return
            "DRAWING STANDARD: European / British / International Construction Standards (Eurocode EN 1990-1999 / ISO 128 / BS 1192 / ISO 19650 / CIBSE). " +
            "SPELLING & TERMINOLOGY: Use strict British/International English spelling (centre, metre, colour, aluminium, vapour, fibre, grey, storeys, earthing, programme) and authentic European/BS AEC terms: " +
            "Lift (not Elevator), WC / Washroom (not Restroom), Plasterboard (not Drywall), Screed, Blockwork, Damp-Proof Course (DPC), Damp-Proof Membrane (DPM), " +
            "Distribution Board (DB, not Panelboard), Socket Outlet (not Receptacle), Earthing (not Grounding), Footpath / Kerb (not Sidewalk/Curb), " +
            "Foul Water / Surface Water (not Sanitary/Stormwater), Dry Riser / Wet Riser (not Standpipe), Extract Air (not Exhaust Air), Means of Escape, Fire Compartment, In-Situ Concrete (RC), Precast Concrete (PC). " +
            "ABBREVIATIONS: For compact tags, callouts, and schedules, prefer ISO/BS shorthand without trailing periods: TYP, UON, NTS, FFL, SSL, FGL, NGL, TOC, TOS, DPC, DPM, C/C, EW, T&B, RC, PC, DB, LV, SVP, RWP, MH, IC. For DesignNoteParagraph prose, use clear Sentence Case British engineering English. " +
            "REBAR NOTATION (Eurocode 2 / BS 8666 / ISO 3766): Always keep universal diameter symbol %%c (never TSSD %%130-%%135) and NEVER use '@' for bar spacing; use '-200 c/c' (e.g., %%c12-200 c/c, %%c8-100/200 c/c (2-leg), 4-%%c22, T&B B/W, BTM, TOP, Links, Ties). " +
            "TYPOGRAPHY: Use UPPERCASE or Title Case for short room/drawing labels and Sentence Case for general design notes; use clean ASCII English punctuation only (never leave Chinese full-width punctuation). " +
            "FLOOR NUMBERING: Follow European floor numbering (首层/一层 -> Ground Floor (GF); 二层 -> First Floor (1F); 三层 -> Second Floor (2F); 地下一层 -> Basement 1 (B1)). " +
            SafetyRedlinePrompt;
    }

    private static string BuildToGbEnglishPrompt()
    {
        return
            "DRAWING STANDARD: Chinese National Standard (GB/T 50001) international English blueprint style. " +
            "TERMINOLOGY & STYLE: Use concise, standard international engineering English faithful to Chinese GB design terminology (e.g., Post-Pour Strip, Parapet Wall, Apron, Flashing, Tie Column, Ring Beam, Seismic Grade, Fire Resistance Rating). " +
            "REBAR NOTATION (ISO 3766 / International GB): Keep universal diameter symbol %%c (never TSSD %%130-%%135) and use '-200 c/c' instead of '@' for bar spacing (e.g., %%c12-200 c/c, %%c8-100/200 c/c (2-leg), 4-%%c22). " +
            "Use clean Title Case for short labels/titles and concise Sentence Case for design notes; use clean ASCII English punctuation only (never leave Chinese full-width punctuation). " +
            "FLOOR NUMBERING: Keep direct GB floor mapping (首层/一层 -> 1F / Ground Floor as context fits, 二层 -> 2F). " +
            SafetyRedlinePrompt;
    }

    private static string BuildFromUsToChinesePrompt()
    {
        return
            "DRAWING STANDARD (LOCALIZATION TO GB CHINESE): The source drawing follows US Construction Standards (AIA / NCS / IBC / ACI / AISC / ASHRAE / NFPA). " +
            "Translate into authentic, concise Chinese GB/T 50001 engineering blueprint terminology. " +
            "ACCURATE US ABBREVIATION LOCALIZATION (translate directly into natural Chinese): " +
            "VIF -> 现场核实; UNO -> 除另有注明外; TYP / TYP. -> 典型; NTS -> 非按比例; AFF -> 距完成面高度; FFE -> 建筑完成面标高 (or 家具设备依上下文); " +
            "TOC -> 混凝土顶标高; TOS -> 钢构件顶标高; BOF -> 基础底标高; FOC -> 混凝土面; OC / O.C. -> 中心距; EW / E.W. -> 双向; T&B -> 顶底双层; " +
            "CJ -> 伸缩缝/控制缝; EJ -> 伸缩缝; GWB -> 石膏板; CMU -> 混凝土空心砌块; CIP -> 现浇混凝土; RO / R.O. -> 洞口毛尺寸; NIC -> 不在本合同范围内; SIM -> 类似; OPP -> 镜像/对称; EQ -> 均分. " +
            "US TERM MAPPING: Elevator -> 电梯; Restroom -> 卫生间; Panelboard -> 配电箱; Receptacle -> 插座; Grounding -> 接地; Drywall -> 轻钢龙骨石膏板隔墙; Sidewalk -> 人行道; Stormwater -> 雨水; Sanitary Sewer -> 污水管; Standpipe -> 消火栓立管; Egress -> 安全疏散. " +
            "REBAR LOCALIZATION: Keep converted Chinese '@' spacing (e.g., %%c12@200, #4@8\") intact; translate T&B E.W. -> 双层双向, T&B -> 顶底双层, E.W. -> 双向, BOT. -> 底筋, TOP -> 面筋, STIRRUPS -> 箍筋, TIES -> 拉筋, CONT. -> 通长. Never convert #4/#5 or inches to mm. " +
            "FLOOR NUMBERING: US 1st Floor / Level 1 -> 首层（或一层）; 2nd Floor -> 二层; 3rd Floor -> 三层. " +
            "PUNCTUATION: Use standard Chinese full-width punctuation (，。；：（）、) in Chinese prose while preserving original numbers, dimensions, feet-inches, material grades, and code IDs verbatim. " +
            SafetyRedlinePrompt;
    }

    private static string BuildFromEuToChinesePrompt()
    {
        return
            "DRAWING STANDARD (LOCALIZATION TO GB CHINESE): The source drawing follows European / British / ISO Standards (Eurocode EN 1990-1999 / ISO 128 / BS 1192 / CIBSE). " +
            "Translate into authentic, concise Chinese GB/T 50001 engineering blueprint terminology. " +
            "ACCURATE EU/BS ABBREVIATION LOCALIZATION (translate directly into natural Chinese): " +
            "UON -> 除另有注明外; TYP -> 典型; NTS -> 非按比例; FFL -> 建筑完成面标高; SSL -> 结构板面标高; SFL -> 结构楼面标高; FGL -> 室外完成地面标高; NGL -> 自然地面标高; " +
            "DPC -> 防潮层; DPM -> 防潮膜; C/C / c/c -> 中心距; EW / B/W -> 双向; T&B -> 顶底双层; RC -> 钢筋混凝土; PC -> 预制混凝土; " +
            "DB -> 配电箱; MDB -> 总配电箱; LV -> 低压; SVP -> 污废水立管; RWP -> 雨水立管; MH -> 检查井; IC -> 检查口/小检查井; WHB -> 洗手盆; WC -> 卫生间. " +
            "EU TERM MAPPING: Lift -> 电梯; Plasterboard -> 石膏板; Screed -> 找平层; Blockwork -> 砌块墙; Earthing -> 接地; Socket Outlet -> 插座; Footpath -> 人行道; Foul Water -> 污水; Surface Water -> 雨水; Dry/Wet Riser -> 干式/湿式消防立管; Extract Air -> 排风; Means of Escape -> 安全疏散; Fire Compartment -> 防火分区; EI 60 / REI 120 -> 耐火极限标记（保留 EI 60 / REI 120 并在需要时译清含义）. " +
            "REBAR LOCALIZATION: Keep converted Chinese '@' spacing (e.g., %%c12@200, %%c8@100/200(2)) intact; translate T&B B/W -> 双层双向, T&B -> 顶底双层, B/W -> 双向, BTM -> 底筋, TOP -> 面筋, Links -> 箍筋, Ties -> 拉筋, Cont. -> 通长. " +
            "FLOOR NUMBERING (EUROPEAN CONVENTION): Ground Floor / GF -> 首层（或一层）; 1st Floor / First Floor -> 二层; 2nd Floor / Second Floor -> 三层; Basement -> 地下室. " +
            "PUNCTUATION: Use standard Chinese full-width punctuation (，。；：（）、) in Chinese prose while preserving original numbers, SI units, concrete/rebar classes (C30/37, B500B), and EN/BS/ISO codes verbatim. " +
            SafetyRedlinePrompt;
    }

    private static string BuildToGbChinesePrompt(string sourceLang)
    {
        var srcHint = sourceLang == "ru"
            ? "The source drawing is in Russian (GOST/SP engineering conventions)."
            : "The source drawing is in international engineering English.";
        return
            $"DRAWING STANDARD (LOCALIZATION TO GB CHINESE): {srcHint} " +
            "Translate into authentic, concise Chinese GB/T 50001 engineering terminology and standard Chinese full-width punctuation (，。；：（）、) while keeping numbers, dimensions, grades, and standard codes verbatim. " +
            SafetyRedlinePrompt;
    }
}
