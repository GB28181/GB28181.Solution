using System.Collections.Generic;

namespace VideoVision.Scenes
{
    /// <summary>场景识别定义：内置识别指令、推荐引擎与默认送模分辨率。</summary>
    public sealed class VisionSceneDefinition
    {
        /// <summary>场景标识（plate / face / ocr / meter）</summary>
        public string Key { get; set; }

        /// <summary>场景名称</summary>
        public string Name { get; set; }

        /// <summary>引擎说明：opencv+llm / llm</summary>
        public string Engine { get; set; }

        /// <summary>是否需要大模型配置（人脸可只做 OpenCV 检测）</summary>
        public bool RequireLlm { get; set; } = true;

        /// <summary>默认送模图像宽度（小图先放大再送模型，提升小目标识别率）</summary>
        public int TargetWidth { get; set; } = 1280;

        /// <summary>内置识别指令</summary>
        public string Prompt { get; set; }
    }

    /// <summary>视频内容识别场景清单（服务端内置，前端只传场景标识）。</summary>
    public static class VisionSceneCatalog
    {
        private static readonly Dictionary<string, VisionSceneDefinition> _all =
            new Dictionary<string, VisionSceneDefinition>
            {
                ["plate"] = new VisionSceneDefinition
                {
                    Key = "plate",
                    Name = "车牌识别",
                    Engine = "opencv+llm",
                    TargetWidth = 1600,
                    Prompt =
                        "请识别图片中的所有机动车车牌。对每个车牌输出：车牌号码、车牌颜色（蓝/黄/绿/白/黑）、" +
                        "车辆类型（小型汽车/大型汽车/新能源等）、车牌在画面中的位置（用九宫格方位描述）。" +
                        "画面中没有车牌时 plates 返回空数组。只输出 JSON，不要输出多余文字：" +
                        "{\"plates\":[{\"plate\":\"\",\"color\":\"\",\"type\":\"\",\"position\":\"\"}]}"
                },
                ["face"] = new VisionSceneDefinition
                {
                    Key = "face",
                    Name = "人脸识别",
                    Engine = "opencv",
                    RequireLlm = false,
                    TargetWidth = 1280,
                    Prompt =
                        "请分析图片中的人脸。逐个人脸给出：性别、年龄段（少年/青年/中年/老年）、是否佩戴口罩、" +
                        "是否正面朝向镜头、在画面中的位置（九宫格方位）。只输出 JSON：" +
                        "{\"count\":0,\"faces\":[{\"gender\":\"\",\"ageRange\":\"\",\"mask\":\"\",\"facing\":\"\",\"position\":\"\"}]}"
                },
                ["ocr"] = new VisionSceneDefinition
                {
                    Key = "ocr",
                    Name = "文字识别",
                    Engine = "opencv+llm",
                    TargetWidth = 1600,
                    Prompt =
                        "请识别图片中出现的所有文字，按阅读顺序逐行输出原文；属于标牌/指示牌的请注明位置。" +
                        "看不清的文字标注「不清晰」，不要臆造内容。只输出 JSON：" +
                        "{\"fullText\":\"\",\"lines\":[{\"text\":\"\",\"position\":\"\"}]}"
                },
                ["meter"] = new VisionSceneDefinition
                {
                    Key = "meter",
                    Name = "水表读数识别",
                    Engine = "opencv+llm",
                    TargetWidth = 1600,
                    Prompt =
                        "这是一张水表照片。请读取水表读数：黑色数字为整数部分，红色数字为小数部分，并说明指针指向的刻度值。" +
                        "看不清或画面中没有水表时在 note 中说明原因，不要猜测。只输出 JSON：" +
                        "{\"reading\":\"\",\"unit\":\"m³\",\"confidence\":0,\"note\":\"\"}"
                }
            };

        /// <summary>全部场景。</summary>
        public static IEnumerable<VisionSceneDefinition> All
        {
            get { return _all.Values; }
        }

        /// <summary>按标识取场景定义，不存在返回 null。</summary>
        public static VisionSceneDefinition Get(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return null;
            }
            _all.TryGetValue(key.Trim().ToLowerInvariant(), out var def);
            return def;
        }
    }
}
