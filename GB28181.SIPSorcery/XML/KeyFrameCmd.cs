﻿using System.Xml.Serialization;

namespace GB28181.Sys.XML
{
    /// <summary>
    /// 强制关键帧命令
    /// </summary>
    [XmlRoot("Control")]
    public class KeyFrameCmd : XmlHelper<KeyFrameCmd>
    {
        private static KeyFrameCmd _instance;
        /// <summary>
        /// 单例模式访问
        /// </summary>
        public static KeyFrameCmd Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new KeyFrameCmd();
                }
                return _instance;
            }
        }

        /// <summary>
        /// 命令类型
        /// </summary>
        [XmlElement("CmdType")]
        public CommandType CommandType { get; set; }

        /// <summary>
        /// 序号
        /// </summary>
        [XmlElement("SN")]
        public int SN { get; set; }

        /// <summary>
        /// 设备编码
        /// </summary>
        [XmlElement("DeviceID")]
        public string DeviceID { get; set; }

        /// <summary>
        /// 强制关键帧标志。
        /// 注意：2016 版元素名就是「IFameCmd」（不是 IFrameCmd），这是 GB/T 28181 命令集里的规定写法
        /// （参见上海地标 DG/TJ 08—2319—2020 的 MANSCDP XSD，枚举值 Send），不要"纠正"成 IFrameCmd；
        /// 2022 版元素名改为 IFrameCmd，由 <see cref="Save(KeyFrameCmd, string)"/> 按版本替换。
        /// </summary>
        [XmlElement("IFameCmd")]
        public string IFameCmd { get; set; }

        /// <summary>
        /// 按协议版本生成关键帧命令报文：2016 用 IFameCmd（标准原文拼写），2022 用 IFrameCmd。
        /// 报文其余字段两版一致，只换元素名。
        /// </summary>
        public static string Save(KeyFrameCmd cmd, string iframeElementName)
        {
            string xml = Instance.Save<KeyFrameCmd>(cmd);
            return string.IsNullOrEmpty(iframeElementName) || iframeElementName == "IFameCmd"
                ? xml
                : xml.Replace("IFameCmd", iframeElementName);
        }
    }
}
