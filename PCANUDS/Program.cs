#pragma warning disable 0618
// =====================================================================
// 任意 UDS 请求交互发送示例：控制台逐条输入十六进制报文（如 10 03、22 F1 90）
// 消息类型为 USDT，ISO-TP 的 PCI、流控帧与超时均由 PCAN-UDS 内部处理
// =====================================================================

using System;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;

using Peak.Can.Uds;
using Peak.Can.IsoTp;
using Peak.Can.Basic;

namespace PCANUDS
{
    internal class Program
    {
        private static readonly cantp_handle CHANNEL = cantp_handle.PCANTP_HANDLE_USBBUS1;
        private const uint TX_ID = 0x732;
        private const uint RX_ID = 0x7B2;
        private const ushort TESTER_ADDR = 0xF1;
        private const ushort ECU_ADDR = 0x10;

        static void Main(string[] args)
        {
            Console.WriteLine("=== PCAN-UDS CAN FD [任意 UDS 请求发送] ===");

            string bitrateFd = "f_clock=80000000,nom_brp=2,nom_tseg1=63,nom_tseg2=16,nom_sjw=16,data_brp=2,data_tseg1=15,data_tseg2=4,data_sjw=4";

            uds_status status = UDSApi.InitializeFD_2013(CHANNEL, bitrateFd);
            if (status == uds_status.PUDS_STATUS_ALREADY_INITIALIZED)
            {
                UDSApi.Uninitialize_2013(CHANNEL);
                status = UDSApi.InitializeFD_2013(CHANNEL, bitrateFd);
            }

            if (!UDSApi.StatusIsOk_2013(status))
            {
                Console.WriteLine($"❌ 初始化失败: 0x{(uint)status:X8}");
                return;
            }
            Console.WriteLine("✅ CAN FD 通道初始化成功。");

            try
            {
                if (!SetupMappings()) return;

                // 交互循环：每输入一条就发一条，便于连续调试不同服务；单条失败不中断后续输入
                while (true)
                {
                    Console.WriteLine();
                    Console.Write("请输入 UDS 请求（十六进制，空格分隔，如 10 03）；输入 exit 退出：");
                    string input = Console.ReadLine();

                    if (string.IsNullOrWhiteSpace(input)) continue;
                    if (string.Equals(input.Trim(), "exit", StringComparison.OrdinalIgnoreCase)) break;

                    byte[] udsData;
                    string reason;
                    if (!TryParseHexBytes(input, out udsData, out reason))
                    {
                        Console.WriteLine($"⚠️ 输入无效：{reason}");
                        continue;
                    }

                    SendUdsRequest(udsData);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 发生未捕获异常: {ex.Message}");
            }
            finally
            {
                UDSApi.Uninitialize_2013(CHANNEL);
                Console.WriteLine("通道已释放。");
            }

            Console.ReadKey();
        }

        /// <summary>
        /// 构造 UDS 请求的消息配置。
        /// </summary>
        /// <returns>用于发送物理寻址 USDT 请求的消息配置。</returns>
        static uds_msgconfig BuildRequestConfig()
        {
            uds_msgconfig config = new uds_msgconfig();
            config.can_id = TX_ID;
            // 通道以 CAN FD 方式初始化，所以消息要带 FD 与 BRS 标志；STANDARD 满足 mapping 对帧格式的强制要求
            config.can_msgtype = cantp_can_msgtype.PCANTP_CAN_MSGTYPE_STANDARD |
                                 cantp_can_msgtype.PCANTP_CAN_MSGTYPE_FD |
                                 cantp_can_msgtype.PCANTP_CAN_MSGTYPE_BRS;
            config.type = uds_msgtype.PUDS_MSGTYPE_USDT;
            config.nai = new uds_netaddrinfo
            {
                protocol = uds_msgprotocol.PUDS_MSGPROTOCOL_ISO_15765_2_11B_NORMAL,
                target_type = cantp_isotp_addressing.PCANTP_ISOTP_ADDRESSING_PHYSICAL,
                source_addr = TESTER_ADDR,
                target_addr = ECU_ADDR,
                extension_addr = 0
            };
            return config;
        }

        /// <summary>
        /// 发送一条任意 UDS 请求并打印 ECU 响应。
        /// </summary>
        /// <param name="udsData">从 SID 开始的纯 UDS 数据，不含任何 ISO-TP PCI 字节。</param>
        /// <remarks>
        /// 消息类型为 PUDS_MSGTYPE_USDT，PCI 封装、流控帧处理与 P2/P2* 超时等待全部由 PCAN-UDS 内部完成，
        /// 调用方只需提供 SID 及其后续参数，不得自行拼接 PCI。
        /// </remarks>
        static void SendUdsRequest(byte[] udsData)
        {
            if (udsData == null || udsData.Length == 0)
            {
                Console.WriteLine("⚠️ 报文为空，已跳过。");
                return;
            }

            uds_msgconfig config = BuildRequestConfig();

            uds_msg reqMsg = new uds_msg();
            uds_msg respMsg = new uds_msg();
            uds_msg cfmMsg = new uds_msg();
            bool reqAllocated = false;
            bool respAllocated = false;
            bool cfmAllocated = false;

            Stopwatch swTotal = Stopwatch.StartNew();
            try
            {
                // 长度传 UDS 数据本身的大小（不含 PCI），底层会按 ISO-TP 规则自行封装
                if (!UDSApi.StatusIsOk_2013(UDSApi.MsgAlloc_2013(out reqMsg, config, (uint)udsData.Length)))
                {
                    Console.WriteLine("❌ 消息缓冲区分配失败。");
                    return;
                }
                reqAllocated = true;

                // USDT 模式下 service_id 指向 SDU 起始处（即 SID 本身），逐字节填入用户输入的数据
                if (reqMsg.links.service_id == IntPtr.Zero)
                {
                    Console.WriteLine("❌ 消息数据区为空，无法写入。");
                    return;
                }
                for (int i = 0; i < udsData.Length; i++)
                {
                    Marshal.WriteByte(reqMsg.links.service_id, i, udsData[i]);
                }

                uds_status status = UDSApi.Write_2013(CHANNEL, ref reqMsg);
                if (!UDSApi.StatusIsOk_2013(status))
                {
                    Console.WriteLine($"❌ 发送失败: 0x{(uint)status:X8}");
                    return;
                }

                status = UDSApi.WaitForService_2013(CHANNEL, ref reqMsg, out respMsg, out cfmMsg);
                respAllocated = UDSApi.StatusIsOk_2013(status);
                cfmAllocated = respAllocated;
                swTotal.Stop();

                if (!respAllocated)
                {
                    Console.WriteLine($"❌ 未收到有效响应: 0x{(uint)status:X8}，耗时 {swTotal.Elapsed.TotalMilliseconds:F3} ms");
                    return;
                }

                // 底层数据指针为空时才会回退；正常情况下 length 就是 ECU 响应的真实字节数
                uint responseLenValue = GetMessageDataLength(respMsg);
                if (responseLenValue == 0) responseLenValue = 8;

                // 循环下标用 int：Marshal.ReadByte 的偏移参数是 int，用 uint 会触发 CS1503
                int responseLen = (int)responseLenValue;
                Console.Write($"<<< [接收成功] 响应 {responseLen} 字节: ");
                for (int i = 0; i < responseLen; i++)
                {
                    Console.Write($"{Marshal.ReadByte(respMsg.links.service_id, i):X2} ");
                }
                Console.WriteLine();
                Console.WriteLine($"   [耗时统计] 请求 → 响应: {swTotal.Elapsed.TotalMilliseconds:F3} ms");
            }
            finally
            {
                // 三个消息缓冲区必须成对释放，否则下一次请求会返回 PUDS_STATUS_MESSAGE_BUFFER_ALREADY_USED
                if (cfmAllocated) UDSApi.MsgFree_2013(ref cfmMsg);
                if (respAllocated) UDSApi.MsgFree_2013(ref respMsg);
                if (reqAllocated) UDSApi.MsgFree_2013(ref reqMsg);
            }
        }

        /// <summary>
        /// 把十六进制文本解析为字节数组。
        /// </summary>
        /// <param name="input">用户输入的文本，如 "10 03"、"22,F1,90" 或不分隔的 "1003"。</param>
        /// <param name="data">解析成功时输出字节数组；失败时为 null。</param>
        /// <param name="error">解析失败的原因描述；成功时为空字符串。</param>
        /// <returns>解析成功返回 true，否则返回 false。</returns>
        static bool TryParseHexBytes(string input, out byte[] data, out string error)
        {
            data = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(input))
            {
                error = "输入为空";
                return false;
            }

            // 逗号统一换成空格，后面只需按空白切分
            string normalized = input.Replace(',', ' ').Trim();
            string[] parts;

            if (normalized.IndexOf(' ') < 0)
            {
                // 无分隔符时按每 2 个字符切分，兼容 "1003" 这类紧凑写法；字符数为奇数说明输错了
                if (normalized.Length % 2 != 0)
                {
                    error = "无分隔符时字符数必须为偶数（如 1003）";
                    return false;
                }
                parts = new string[normalized.Length / 2];
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = normalized.Substring(i * 2, 2);
                }
            }
            else
            {
                parts = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            }

            List<byte> bytes = new List<byte>(parts.Length);
            foreach (string part in parts)
            {
                byte value;
                // 每段只允许 1~2 位，避免把 "1004" 这类错写静默截断成 0x00
                if (part.Length > 2 ||
                    !byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                {
                    error = $"存在非法十六进制片段：{part}";
                    return false;
                }
                bytes.Add(value);
            }

            // ISO-TP 单次传输上限 4095 字节（PCANTP_MAX_LENGTH_ISOTP2004），避免误粘贴超长文本导致底层异常
            const int MaxUdsLength = 4095;
            if (bytes.Count > MaxUdsLength)
            {
                error = $"报文长度 {bytes.Count} 字节超过上限 {MaxUdsLength} 字节";
                return false;
            }

            data = bytes.ToArray();
            return true;
        }

        /// <summary>
        /// 读取消息的实际数据长度（字节数）。
        /// </summary>
        /// <param name="msg">已接收的 UDS 消息，其底层 cantp_msg 保存真实帧长。</param>
        /// <returns>实际数据字节数；底层数据指针为空时返回 0，由调用方决定回退值。</returns>
        static uint GetMessageDataLength(uds_msg msg)
        {
            // msgdata 是 IntPtr 裸指针，必须由 Msgdata_any_Copy 内部执行 PtrToStructure 才能读到 length；
            // 直接对指针调用 GetType() 只会得到 System.IntPtr，永远找不到 canfd/length 字段（原实现的缺陷）。
            // cantp_msgdata、_can、_canfd、_isotp 四种结构体的前五个字段（flags、length、data、netstatus、options）
            // 布局一致，故用 any 形态取 length 对任意消息类型都安全，无需按 msg.type 分支。
            if (msg.msg.Msgdata == IntPtr.Zero) return 0;
            return msg.msg.Msgdata_any_Copy.length;
        }

        static bool SetupMappings()
        {
            uds_mapping mapTx = new uds_mapping
            {
                can_id = TX_ID,
                can_id_flow_ctrl = RX_ID,
                can_msgtype = cantp_can_msgtype.PCANTP_CAN_MSGTYPE_STANDARD,
                // USDT 下 can_tx_dlc 是分段消息的默认 DLC：设 15 会把 2 字节请求撑成 64 字节填充帧，取 8 与手册示例一致
                can_tx_dlc = 8,
                nai = new uds_netaddrinfo { protocol = uds_msgprotocol.PUDS_MSGPROTOCOL_ISO_15765_2_11B_NORMAL, target_type = cantp_isotp_addressing.PCANTP_ISOTP_ADDRESSING_PHYSICAL, source_addr = TESTER_ADDR, target_addr = ECU_ADDR }
            };
            if (!UDSApi.StatusIsOk_2013(UDSApi.AddMapping_2013(CHANNEL, ref mapTx))) return false;

            uds_mapping mapRx = new uds_mapping
            {
                can_id = RX_ID,
                can_id_flow_ctrl = TX_ID,
                can_msgtype = cantp_can_msgtype.PCANTP_CAN_MSGTYPE_STANDARD,
                can_tx_dlc = 8,   // 同上：响应方向同样按经典帧长 8 字节打底，由 ISO-TP 负责分段
                nai = new uds_netaddrinfo { protocol = uds_msgprotocol.PUDS_MSGPROTOCOL_ISO_15765_2_11B_NORMAL, target_type = cantp_isotp_addressing.PCANTP_ISOTP_ADDRESSING_PHYSICAL, source_addr = ECU_ADDR, target_addr = TESTER_ADDR }
            };
            return UDSApi.StatusIsOk_2013(UDSApi.AddMapping_2013(CHANNEL, ref mapRx));
        }

    }
}