using System.Globalization;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 建筑工程高频短语/图名/索引/标高参数化规则翻译器（零 AutoCAD 依赖，纯词库扩展规则，面向“非AI翻译 [灰度]”）：
/// - 专门处理含动态楼层数、图号、轴号、尺寸、标高、防火等级、材料牌号的工程短标注；
/// - 严格遵循国标（GB）/ 美标（US）/ 欧标（EU）三标准楼层与缩写差异；
/// - 不对自由长句做规则拼接，保证结果准确可控。
/// </summary>
public static class EngineeringPatternTranslator
{
    private static readonly Regex ZhFloorDrawingRegex = new(
        @"^(地下|地上)?\s*([一二两三四五六七八九十\d]+)\s*层\s*(.*?)\s*(平面图|立面图|剖面图|布置图|系统图|大样图|详图|配筋图)$",
        RegexOptions.Compiled);

    private static readonly Regex ZhFloorRoomRegex = new(
        @"^(地下|地上)?\s*([一二两三四五六七八九十\d]+)\s*层\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex ZhSeeDetailRegex = new(
        @"^(?:做法)?(?:详见|详图见|见详图|参见|见图集|见)\s*([A-Za-z0-9\u4E00-\u9FFF\-\/\.#（）()]+)$",
        RegexOptions.Compiled);

    private static readonly Regex ZhHeightAboveFloorRegex = new(
        @"^(?:距地|离地|安装高度|底距地|中心距地)\s*([+-]?\d+(?:\.\d+)?)\s*(mm|cm|m)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ZhFireDoorWithCodeRegex = new(
        @"^([甲乙丙])级防火(门|窗|卷帘)\s*([A-Za-z0-9\-_\/\(\)]*)$",
        RegexOptions.Compiled);

    private static readonly Regex ZhScaleLabelRegex = new(
        @"^比例\s*[:：]?\s*(\d+\s*[:：]\s*\d+)$",
        RegexOptions.Compiled);

    private static readonly Regex ZhElevationLabelRegex = new(
        @"^(?:标高|完成面标高|结构标高|建筑标高|底标高|顶标高)\s*[:：]?\s*([±+-]?\d+(?:\.\d+)?)\s*(m|mm)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ZhAxisLabelRegex = new(
        @"^([A-Za-z0-9\-~～/]+)\s*轴\s*(立面图|剖面图|详图|墙|梁|柱)?$",
        RegexOptions.Compiled);

    private static readonly Regex ZhConcreteMaterialRegex = new(
        @"^(C\d{2}(?:/\d{2})?|MU\d+(?:\.\d+)?|M\d+(?:\.\d+)?|Q\d{3}[A-D]?|HRB\d{3}E?)\s*(防水|抗渗|细石|素|钢筋|自密实)?\s*(混凝土|砂浆|砌块|砖|钢|钢筋)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ZhNumberedRoomPrefixRegex = new(
        @"^(\d+#|No\.\d+|[A-Z]\d*-?)\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 英 -> 中高频工程短语模板
    private static readonly Regex EnSeeDetailRegex = new(
        @"^(?:SEE|REFER\s+TO)\s+(?:DETAIL|DWG\.?|DRAWING|SHEET|SECTION)\s+([A-Za-z0-9\-\/\.#]+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EnAffHeightRegex = new(
        @"^(\d+(?:\.\d+)?(?:\s*(?:mm|m|cm|""|'))?)\s*(?:A\.?F\.?F\.?|ABOVE\s+(?:FFL|FINISHED\s+FLOOR))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EnScaleRegex = new(
        @"^SCALE\s*[:：]?\s*(\d+\s*[:：]\s*\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EnFloorPlanRegex = new(
        @"^(GROUND|BASEMENT\s*(?:LEVEL\s*)?[B]?\d+|\d+(?:ST|ND|RD|TH)|FIRST|SECOND|THIRD|FOURTH|FIFTH|TYPICAL|ROOF)\s+(?:FLOOR|LEVEL)?\s*(PLAN|LIGHTING\s+PLAN|POWER\s+PLAN|PLUMBING\s+PLAN|HVAC\s+PLAN|LAYOUT)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Dictionary<string, (string Gb, string Us, string Eu, string Ru)> DrawingTypeMap = new(StringComparer.Ordinal)
    {
        ["平面图"] = ("Floor Plan", "FLOOR PLAN", "Floor Plan", "План этажа"),
        ["立面图"] = ("Elevation", "ELEVATION", "Elevation", "Фасад"),
        ["剖面图"] = ("Section", "SECTION", "Section", "Разрез"),
        ["布置图"] = ("Layout Plan", "LAYOUT PLAN", "General Arrangement Plan", "План расположения"),
        ["系统图"] = ("System Diagram", "RISER DIAGRAM", "Schematic Diagram", "Принципиальная схема"),
        ["大样图"] = ("Enlarged Detail", "ENLARGED DETAIL", "Detail Drawing", "Детальный чертеж"),
        ["详图"] = ("Detail", "DETAIL", "Detail", "Узел"),
        ["配筋图"] = ("Reinforcement Plan", "REINFORCEMENT PLAN", "Reinforcement Layout", "Схема армирования")
    };

    public static bool TryTranslate(
        string text,
        string sourceLang,
        string targetLang,
        string drawingStandard,
        Func<string, string?> subPhraseResolver,
        out string translated)
    {
        translated = string.Empty;
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;

        var src = (sourceLang ?? "zh").Trim().ToLowerInvariant();
        var dst = (targetLang ?? "en").Trim().ToLowerInvariant();
        var std = DrawingStandards.Normalize(drawingStandard);

        if (src == "zh" && (dst == "en" || dst == "ru"))
        {
            return TryTranslateFromChinese(trimmed, dst, std, subPhraseResolver, out translated);
        }

        if (src == "en" && dst == "zh")
        {
            return TryTranslateEnglishToChinese(trimmed, std, out translated);
        }

        return false;
    }

    private static bool TryTranslateFromChinese(
        string text,
        string dst,
        string std,
        Func<string, string?> subPhraseResolver,
        out string translated)
    {
        translated = string.Empty;

        // 1. 比例 1:100
        var mScale = ZhScaleLabelRegex.Match(text);
        if (mScale.Success)
        {
            var ratio = mScale.Groups[1].Value.Replace("：", ":").Replace(" ", "");
            translated = dst == "ru" ? $"Масштаб {ratio}" : $"Scale {ratio}";
            return true;
        }

        // 2. 标高 ±0.000 / 结构标高 -4.500m / 底标高 / 顶标高
        var mElev = ZhElevationLabelRegex.Match(text);
        if (mElev.Success)
        {
            var val = mElev.Groups[1].Value;
            var unit = mElev.Groups[2].Value;
            var prefix = text.StartsWith("结构", StringComparison.Ordinal)
                ? (dst == "ru" ? "Отметка констр." : std == DrawingStandards.Eu ? "SSL" : "TOS / Struct. El.")
                : text.StartsWith("完成面", StringComparison.Ordinal) || text.StartsWith("建筑", StringComparison.Ordinal)
                    ? (dst == "ru" ? "Отметка чист. пола" : std == DrawingStandards.Eu ? "FFL" : "FFL / Fin. Fl.")
                    : text.StartsWith("底标高", StringComparison.Ordinal)
                        ? (dst == "ru" ? "Отметка низа" : std == DrawingStandards.Us ? "BOT. EL." : "Bot. Level")
                        : text.StartsWith("顶标高", StringComparison.Ordinal)
                            ? (dst == "ru" ? "Отметка верха" : std == DrawingStandards.Us ? "TOP EL." : "Top Level")
                            : (dst == "ru" ? "Отметка" : std == DrawingStandards.Eu ? "Level" : "EL.");
            translated = $"{prefix} {val}{unit}".Trim();
            return true;
        }

        // 3. 距地 1200mm / 安装高度 1.4m / 距地 1.4（绝不捏造缺失单位，防止 1.4m 变成 1.4mm）
        var mHeight = ZhHeightAboveFloorRegex.Match(text);
        if (mHeight.Success)
        {
            var val = mHeight.Groups[1].Value;
            var unit = mHeight.Groups[2].Value;
            var datumPrefix = text.StartsWith("底距地", StringComparison.Ordinal)
                ? (dst == "ru" ? "Низ на высоте " : std == DrawingStandards.Us ? "BOT. " : "Bot. ")
                : text.StartsWith("中心距地", StringComparison.Ordinal)
                    ? (dst == "ru" ? "Ось на высоте " : "CL ")
                    : string.Empty;
            translated = dst == "ru"
                ? $"{(string.IsNullOrEmpty(datumPrefix) ? "На высоте " : datumPrefix)}{val}{unit} от пола"
                : std == DrawingStandards.Us
                    ? $"{datumPrefix}{val}{unit} AFF"
                    : $"{datumPrefix}{val}{unit} Above FFL";
            return true;
        }

        // 4. 甲/乙/丙级防火门/窗/卷帘 + 可选编号
        var mFire = ZhFireDoorWithCodeRegex.Match(text);
        if (mFire.Success)
        {
            var grade = mFire.Groups[1].Value;
            var kind = mFire.Groups[2].Value;
            var code = mFire.Groups[3].Value.Trim();

            string core;
            if (dst == "ru")
            {
                var ei = grade == "甲" ? "EI 90" : grade == "乙" ? "EI 60" : "EI 30";
                var objRu = kind == "门" ? "Противопожарная дверь" : kind == "窗" ? "Противопожарное окно" : "Противопожарная штора";
                core = $"{objRu} {ei}";
            }
            else if (std == DrawingStandards.Us)
            {
                var rating = grade == "甲" ? "1.5-HR" : grade == "乙" ? "1-HR" : "45-MIN";
                var objUs = kind == "门" ? "FIRE RATED DOOR" : kind == "窗" ? "FIRE RATED WINDOW" : "FIRE SHUTTER";
                core = $"{rating} {objUs}";
            }
            else if (std == DrawingStandards.Eu)
            {
                var fd = grade == "甲" ? "FD90" : grade == "乙" ? "FD60" : "FD30";
                var objEu = kind == "门" ? "Fire Door" : kind == "窗" ? "Fire Window" : "Fire Shutter";
                core = $"{fd} {objEu}";
            }
            else
            {
                var cls = grade == "甲" ? "Class A" : grade == "乙" ? "Class B" : "Class C";
                var objGb = kind == "门" ? "Fire Door" : kind == "窗" ? "Fire Window" : "Fire Shutter";
                core = $"{cls} {objGb}";
            }

            translated = string.IsNullOrEmpty(code) ? core : $"{core} {code}";
            return true;
        }

        // 5. 材料牌号 + 构造材料（C30防水混凝土、HRB400钢筋）
        var mMat = ZhConcreteMaterialRegex.Match(text);
        if (mMat.Success)
        {
            var grade = mMat.Groups[1].Value.ToUpperInvariant();
            var mod = mMat.Groups[2].Value;
            var mat = mMat.Groups[3].Value;

            if (dst == "ru")
            {
                var modRu = mod switch
                {
                    "防水" => "водонепроницаемый ",
                    "抗渗" => "водонепроницаемый ",
                    "细石" => "мелкозернистый ",
                    "素" => "неармированный ",
                    "钢筋" => "железобетон ",
                    "自密实" => "самоуплотняющийся ",
                    _ => ""
                };
                var matRu = mat switch
                {
                    "混凝土" => "Бетон",
                    "砂浆" => "Раствор",
                    "砌块" => "Блок",
                    "砖" => "Кирпич",
                    "钢筋" => "Арматура",
                    _ => "Сталь"
                };
                translated = string.IsNullOrEmpty(modRu)
                    ? $"{matRu} {grade}"
                    : $"{matRu} {modRu.Trim()} {grade}";
                return true;
            }

            var modEn = mod switch
            {
                "防水" => "Waterproof",
                "抗渗" => "Impermeable",
                "细石" => "Fine Aggregate",
                "素" => "Plain",
                "钢筋" => "Reinforced",
                "自密实" => "Self-Compacting",
                _ => ""
            };
            var matEn = mat switch
            {
                "混凝土" => "Concrete",
                "砂浆" => "Mortar",
                "砌块" => "Block",
                "砖" => "Brick",
                "钢筋" => "Rebar",
                _ => "Steel"
            };
            translated = string.IsNullOrEmpty(modEn) ? $"{grade} {matEn}" : $"{grade} {modEn} {matEn}";
            return true;
        }

        // 6. 详图见建施-05 / 详见A-101
        var mRef = ZhSeeDetailRegex.Match(text);
        if (mRef.Success)
        {
            var refTarget = mRef.Groups[1].Value.Trim();
            if (!CadTextFilter.ContainsCjk(refTarget))
            {
                translated = dst == "ru" ? $"См. узел {refTarget}" : $"See Detail {refTarget}";
                return true;
            }

            // 处理常见图别中文前缀：建施/结施/设施/电施/水施/暖施
            var mappedRef = ReplaceDrawingCodePrefix(refTarget);
            if (!CadTextFilter.ContainsCjk(mappedRef))
            {
                translated = dst == "ru" ? $"См. чертеж {mappedRef}" : $"Refer to Dwg. {mappedRef}";
                return true;
            }
        }

        // 7. 轴线立面/剖面（如 1-9轴立面图、A轴剖面图）
        var mAxis = ZhAxisLabelRegex.Match(text);
        if (mAxis.Success)
        {
            var axis = mAxis.Groups[1].Value.Replace("～", "-").Replace("~", "-");
            var suffix = mAxis.Groups[2].Value;
            if (string.IsNullOrEmpty(suffix))
            {
                translated = dst == "ru" ? $"Ось {axis}" : $"Grid {axis}";
                return true;
            }
            var sufEn = suffix switch
            {
                "立面图" => dst == "ru" ? "Фасад по оси" : "Elevation along Grid",
                "剖面图" => dst == "ru" ? "Разрез по оси" : "Section along Grid",
                "详图" => dst == "ru" ? "Узел по оси" : "Detail at Grid",
                "墙" => dst == "ru" ? "Стена по оси" : "Wall along Grid",
                "梁" => dst == "ru" ? "Балка по оси" : "Beam along Grid",
                "柱" => dst == "ru" ? "Колонна по оси" : "Column at Grid",
                _ => ""
            };
            if (!string.IsNullOrEmpty(sufEn))
            {
                translated = $"{sufEn} {axis}";
                return true;
            }
        }

        // 8. X层 + 可选专业 + 平面图/立面图/布置图（如 地下二层照明平面图、三层平面图）
        var mFloorDwg = ZhFloorDrawingRegex.Match(text);
        if (mFloorDwg.Success && TryParseChineseOrArabicInt(mFloorDwg.Groups[2].Value, out var floorNum))
        {
            var isBasement = mFloorDwg.Groups[1].Value == "地下";
            var middle = mFloorDwg.Groups[3].Value.Trim();
            var dwgKind = mFloorDwg.Groups[4].Value;

            var floorLabel = FormatFloorLabel(floorNum, isBasement, dst, std);
            string? middleTranslated = null;
            if (!string.IsNullOrEmpty(middle))
            {
                middleTranslated = subPhraseResolver(middle);
                if (string.IsNullOrWhiteSpace(middleTranslated))
                {
                    return false;
                }
            }

            if (DrawingTypeMap.TryGetValue(dwgKind, out var map))
            {
                var kindLabel = dst == "ru"
                    ? map.Ru
                    : std == DrawingStandards.Us ? map.Us
                    : std == DrawingStandards.Eu ? map.Eu
                    : map.Gb;
                // 消除 "1st Floor Floor Plan" / "Ground Floor Floor Plan" 重复的 Floor
                if (dst == "en" && dwgKind == "平面图" && string.IsNullOrWhiteSpace(middleTranslated) &&
                    floorLabel.EndsWith("Floor", StringComparison.OrdinalIgnoreCase))
                {
                    kindLabel = std == DrawingStandards.Us ? "PLAN" : "Plan";
                }
                translated = string.IsNullOrWhiteSpace(middleTranslated)
                    ? $"{floorLabel} {kindLabel}"
                    : $"{floorLabel} {middleTranslated} {kindLabel}";
                return true;
            }
        }

        // 9. X层 + 房间/设施短语（如 地下一层配电室、二层男卫生间）
        var mFloorRoom = ZhFloorRoomRegex.Match(text);
        if (mFloorRoom.Success && TryParseChineseOrArabicInt(mFloorRoom.Groups[2].Value, out var fNum))
        {
            var tail = mFloorRoom.Groups[3].Value.Trim();
            if (tail.Length <= 14)
            {
                var tailTranslated = subPhraseResolver(tail);
                if (!string.IsNullOrWhiteSpace(tailTranslated))
                {
                    var floorLabel = FormatFloorLabel(fNum, mFloorRoom.Groups[1].Value == "地下", dst, std);
                    translated = $"{floorLabel} {tailTranslated}";
                    return true;
                }
            }
        }

        // 10. 编号前缀 + 词库短语（如 1#楼梯间、2#配电箱、A1办公楼）
        var mNumPrefix = ZhNumberedRoomPrefixRegex.Match(text);
        if (mNumPrefix.Success)
        {
            var prefix = mNumPrefix.Groups[1].Value;
            var rest = mNumPrefix.Groups[2].Value.Trim();
            if (rest.Length >= 2 && rest.Length <= 16)
            {
                var restTrans = subPhraseResolver(rest);
                if (!string.IsNullOrWhiteSpace(restTrans))
                {
                    translated = $"{prefix} {restTrans}";
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryTranslateEnglishToChinese(string text, string std, out string translated)
    {
        translated = string.Empty;

        var mScale = EnScaleRegex.Match(text);
        if (mScale.Success)
        {
            translated = $"比例 {mScale.Groups[1].Value.Replace("：", ":").Replace(" ", "")}";
            return true;
        }

        var mDetail = EnSeeDetailRegex.Match(text);
        if (mDetail.Success)
        {
            translated = $"详见 {mDetail.Groups[1].Value}";
            return true;
        }

        var mAff = EnAffHeightRegex.Match(text);
        if (mAff.Success)
        {
            var val = mAff.Groups[1].Value.Trim();
            translated = string.IsNullOrEmpty(val) ? "距建筑完成面" : $"距完成面 {val}";
            return true;
        }

        var mFloorPlan = EnFloorPlanRegex.Match(text);
        if (mFloorPlan.Success)
        {
            var floorRaw = mFloorPlan.Groups[1].Value.Trim().ToUpperInvariant();
            var planRaw = mFloorPlan.Groups[2].Value.Trim().ToUpperInvariant();
            var floorZh = TranslateEnglishFloorToZh(floorRaw, std);
            var planZh = planRaw switch
            {
                "LIGHTING PLAN" => "照明平面图",
                "POWER PLAN" => "动力平面图",
                "PLUMBING PLAN" => "给排水平面图",
                "HVAC PLAN" => "暖通平面图",
                "LAYOUT" => "布置图",
                _ => "平面图"
            };
            if (!string.IsNullOrEmpty(floorZh))
            {
                translated = floorZh + planZh;
                return true;
            }
        }

        return false;
    }

    private static string ReplaceDrawingCodePrefix(string input)
    {
        var result = input;
        var pairs = new (string Zh, string En)[]
        {
            ("建施", "Arch."),
            ("结施", "Struct."),
            ("水施", "Plumb."),
            ("暖施", "HVAC."),
            ("电施", "Elec."),
            ("设施", "MEP."),
            ("图集", "Atlas")
        };
        foreach (var (zh, en) in pairs)
        {
            result = result.Replace(zh, en);
        }
        return result;
    }

    private static string FormatFloorLabel(int num, bool isBasement, string dst, string std)
    {
        if (dst == "ru")
        {
            return isBasement ? $"Подвал -{num} эт." : $"{num}-й этаж";
        }

        if (isBasement)
        {
            return std == DrawingStandards.Eu ? $"Basement B{num}" : $"Basement Level {num}";
        }

        // 欧标首层规则：1层 = Ground Floor，2层 = 1st Floor，N层 = (N-1)th Floor
        if (std == DrawingStandards.Eu)
        {
            if (num == 1) return "Ground Floor";
            return $"{FormatOrdinal(num - 1)} Floor";
        }

        return $"{FormatOrdinal(num)} Floor";
    }

    private static string FormatOrdinal(int n)
    {
        var mod100 = n % 100;
        if (mod100 is >= 11 and <= 13) return $"{n}th";
        return (n % 10) switch
        {
            1 => $"{n}st",
            2 => $"{n}nd",
            3 => $"{n}rd",
            _ => $"{n}th"
        };
    }

    private static string TranslateEnglishFloorToZh(string floorUpper, string std)
    {
        if (floorUpper == "GROUND") return "一层";
        if (floorUpper == "TYPICAL") return "标准层";
        if (floorUpper == "ROOF") return "屋顶";
        if (floorUpper.StartsWith("BASEMENT", StringComparison.Ordinal))
        {
            var digits = Regex.Match(floorUpper, @"\d+").Value;
            return string.IsNullOrEmpty(digits) ? "地下室" : $"地下{digits}层";
        }

        var num = floorUpper switch
        {
            "FIRST" => 1,
            "SECOND" => 2,
            "THIRD" => 3,
            "FOURTH" => 4,
            "FIFTH" => 5,
            _ => int.TryParse(Regex.Match(floorUpper, @"\d+").Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0
        };
        if (num <= 0) return string.Empty;

        // 欧标汉化：1st Floor -> 二层
        var zhNum = std == DrawingStandards.Eu ? num + 1 : num;
        return zhNum switch
        {
            1 => "一层",
            2 => "二层",
            3 => "三层",
            4 => "四层",
            5 => "五层",
            _ => $"{zhNum}层"
        };
    }

    private static bool TryParseChineseOrArabicInt(string token, out int value)
    {
        value = 0;
        var clean = token.Trim();
        if (int.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0 && value <= 200)
        {
            return true;
        }

        var map = new Dictionary<char, int>
        {
            ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4, ['五'] = 5,
            ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
        };

        if (clean == "十") { value = 10; return true; }
        if (clean.Length == 1 && map.TryGetValue(clean[0], out value)) return true;
        if (clean.Length == 2 && clean[0] == '十' && map.TryGetValue(clean[1], out var ones))
        {
            value = 10 + ones;
            return true;
        }
        if (clean.Length == 2 && clean[1] == '十' && map.TryGetValue(clean[0], out var tens))
        {
            value = tens * 10;
            return true;
        }
        if (clean.Length == 3 && clean[1] == '十' && map.TryGetValue(clean[0], out var t) && map.TryGetValue(clean[2], out var o))
        {
            value = t * 10 + o;
            return true;
        }
        return false;
    }
}
