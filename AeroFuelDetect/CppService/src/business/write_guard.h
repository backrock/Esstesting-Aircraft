#pragma once
// 写入白名单：只有动作表实际使用的 24 个 DM 寄存器允许写。
// 这里是最后一道业务闸门，和 HostLink 的协议边界分开：
//   - 本文件管"能不能写这个地址、这个字数"；
//   - hostlink 管"地址/字数是否超出 PLC 协议上限"。
#include <string>

namespace business {

// addr 是 DM 偏移，count 是这一帧要写的连续字数。
bool IsAllowedWrite(unsigned int addr, unsigned int count);

// 给界面/日志看的拒绝原因，含 D 地址与字数。
std::string WriteRejectReason(unsigned int addr, unsigned int count);

} // namespace business
