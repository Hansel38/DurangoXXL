using System;
using System.Collections.Generic;
using System.Linq;
using Durango.Network;
using Messages;
using Shared.Chat;

namespace Durango.Online;

// ═══════════════════════════════════════════════════════════════════════════════════
// Clan runtime handlers.
//
// HTTP read models are served by Gateway (/clans and /clans/{id}) from the shared
// ClanRegistry. The registry is persisted once per cluster, not inside WorldContext,
// because players can belong to the same clan while standing on different islands.
//
// Implemented TCP actions in this first phase:
//   create, apply, approve/reject application, leave, kick, rename, edit notice/intro,
//   and assign an existing role. Role permissions are checked on the server.
//
// Advanced features not yet enabled:
//   invites, custom role definitions/order, emblems, clan fund donations, clan rewards,
//   clan research, clan-only chat routing, war and emblem cooldown rules.
//
// The client DLL does not specify a clan creation price or capacity policy. Creation is
// explicitly free in this server build; capacity 20 is a configurable-later server policy,
// not a value inferred from the original client.
// ═══════════════════════════════════════════════════════════════════════════════════

public partial class Player
{
    // แคชสวิตช์แจ้งเตือนแชทช่องเผ่าใน connection ปัจจุบัน
    // ค่าจริงถูกคัดลอกลง PlayerContext.ClanChannelNotifications ทุกครั้งที่ Toggle
    // และ GetClanNotificationEnabled จะกู้ค่ากลับมาเมื่อผู้เล่นเชื่อมต่อใหม่
    // null หมายถึงยังไม่ hydrate; map ว่างหมายถึงปิดทุก channel
    private Dictionary<ChannelType, bool> _clanChannelNotifications;

    private void RegisterClanHandlers()
    {
        // ── Core clan lifecycle and membership actions ───────────────────────────────────

        // MakeClan (3651) — create a persistent cluster-wide record before acknowledging success.
        // The selected Currency is retained by the protocol, but this server build has no creation fee.
        _connection.Recv(delegate(MakeClan msg, PacketHeader header)
        {
            string name = (msg.ClanName ?? string.Empty).Trim();
            Console.WriteLine($"[clan] MakeClan received from {EntityId}: currency={msg.Currency}, name_length={name.Length}");
            if (_clanRegistry == null) { AbortClan(header.Seq, "ระบบเผ่ายังไม่พร้อมใช้งาน"); return; }
            if (!string.IsNullOrEmpty(CurrentMember.ClanId) || !string.IsNullOrEmpty(CurrentMember.ApplyingClanId))
            { AbortClan(header.Seq, "คุณเป็นสมาชิกหรือกำลังสมัครเข้าเผ่าอยู่แล้ว"); return; }
            if (name.Length == 0 || name.Length > 32 || name.Any(char.IsControl))
            { AbortClan(header.Seq, "ชื่อเผ่าต้องมีความยาว 1–32 ตัวอักษร"); return; }
            if (_clanRegistry.FindByName(name) != null)
            { AbortClan(header.Seq, "มีเผ่าชื่อนี้อยู่แล้ว"); return; }

            ClanRecord clan;
            try { clan = _clanRegistry.Create(name, EntityId); }
            catch (Exception e)
            {
                Console.WriteLine("[clan] create failed: " + e.Message);
                AbortClan(header.Seq, "ไม่สามารถสร้างเผ่าได้");
                return;
            }
            if (!SaveClanRegistry())
            {
                _clanRegistry.Remove(clan.Id);
                AbortClan(header.Seq, "บันทึกข้อมูลเผ่าไม่สำเร็จ");
                return;
            }

            // The client DLL exposes the selected currency but does not define a server-side price.
            // This first implementation deliberately treats creation as free.
            SetClanMember(_context, clan.Id, clan.Name, ClanRecord.LeaderRoleId, string.Empty);
            NotifyCurrentClanMemberChanged();
            Send(new OK(), header.Seq);
        });

        // JoinClan (3655) — ขอเข้าเผ่า (จากหน้าค้นหาเผ่า) · client/ClanSystem.cs:484-496
        // .On<OK> เด้งป้าย "ยื่นใบสมัครแล้ว" · .All → HandleResult
        _connection.Recv(delegate(JoinClan msg, PacketHeader header)
        {
            ClanRecord clan = _clanRegistry?.Find(msg.ClanId);
            Member member = CurrentMember;
            if (clan == null) { AbortClan(header.Seq, "ไม่พบเผ่าที่เลือก"); return; }
            if (!string.IsNullOrEmpty(member.ClanId) || !string.IsNullOrEmpty(member.ApplyingClanId))
            { AbortClan(header.Seq, "คุณเป็นสมาชิกหรือกำลังสมัครเข้าเผ่าอยู่แล้ว"); return; }
            if (clan.MemberCount >= clan.Capacity) { AbortClan(header.Seq, "เผ่านี้มีสมาชิกเต็มแล้ว"); return; }
            if (clan.Members.ContainsKey(EntityId) || clan.Appliers.Contains(EntityId, StringComparer.Ordinal))
            { AbortClan(header.Seq, "คุณได้สมัครเข้าเผ่านี้ไปแล้ว"); return; }

            clan.Appliers.Add(EntityId);
            if (!SaveClanRegistry())
            {
                clan.Appliers.Remove(EntityId);
                AbortClan(header.Seq, "บันทึกใบสมัครไม่สำเร็จ");
                return;
            }
            SetClanMember(_context, string.Empty, string.Empty, -1, clan.Id);
            NotifyCurrentClanMemberChanged();
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // LeaveClan (3652) — members may leave; a departing leader hands leadership to
        // the highest-grade remaining member, with a deterministic entity-id tie-break.
        _connection.Recv(delegate(LeaveClan msg, PacketHeader header)
        {
            ClanRecord clan = _clanRegistry?.Find(CurrentMember.ClanId);
            if (clan == null || (!string.IsNullOrEmpty(msg.ClanId) && msg.ClanId != clan.Id) ||
                !clan.Members.TryGetValue(EntityId, out int currentRole))
            { AbortClan(header.Seq, "คุณไม่ได้เป็นสมาชิกของเผ่านี้"); return; }

            var oldMembers = new Dictionary<string, int>(clan.Members, StringComparer.Ordinal);
            var oldAppliers = new List<string>(clan.Appliers);
            clan.Members.Remove(EntityId);
            PlayerContext newLeaderContext = null;
            string newLeaderId = null;
            if (currentRole == ClanRecord.LeaderRoleId && clan.Members.Count > 0)
            {
                newLeaderId = clan.Members
                    .OrderByDescending(pair => clan.RoleInfos.TryGetValue(pair.Value, out ClanRoleRecord role) ? role.Grade : -1)
                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key).First();
                newLeaderContext = _resolvePlayerContext?.Invoke(newLeaderId);
                if (newLeaderContext == null)
                {
                    clan.Members.Clear();
                    foreach (var pair in oldMembers) clan.Members[pair.Key] = pair.Value;
                    AbortClan(header.Seq, "ไม่สามารถโอนตำแหน่งหัวหน้าให้สมาชิกคนอื่นได้");
                    return;
                }
                clan.Members[newLeaderId] = ClanRecord.LeaderRoleId;
            }

            bool deleted = clan.Members.Count == 0;
            string[] disbandedApplicants = deleted ? clan.Appliers.ToArray() : Array.Empty<string>();
            if (deleted)
            {
                _clanRegistry.Remove(clan.Id);
                clan.Appliers.Clear();
            }
            if (!SaveClanRegistry())
            {
                if (deleted)
                {
                    _clanRegistry.Clans[clan.Id] = clan;
                    clan.Appliers.Clear();
                    clan.Appliers.AddRange(oldAppliers);
                }
                clan.Members.Clear();
                foreach (var pair in oldMembers) clan.Members[pair.Key] = pair.Value;
                AbortClan(header.Seq, "บันทึกการออกจากเผ่าไม่สำเร็จ");
                return;
            }

            if (newLeaderContext != null)
            {
                SetClanMember(newLeaderContext, clan.Id, clan.Name, ClanRecord.LeaderRoleId, string.Empty);
                PersistAndNotifyClanMember(newLeaderContext);
            }
            SetClanMember(_context, string.Empty, string.Empty, -1, string.Empty);
            NotifyCurrentClanMemberChanged();
            foreach (string applicantId in disbandedApplicants)
            {
                PlayerContext applicant = _resolvePlayerContext?.Invoke(applicantId);
                if (applicant == null) continue;
                SetClanMember(applicant, string.Empty, string.Empty, -1, string.Empty);
                PersistAndNotifyClanMember(applicant);
            }
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // RenameClan (36510) — เปลี่ยนชื่อเผ่า · client/ClanSystem.cs:453-465
        // .All → ถ้าสำเร็จเรียก RefreshPlayerClan() ไปโหลดเผ่าใหม่จาก gateway
        _connection.Recv(delegate(RenameClan msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            string name = (msg.ClanName ?? string.Empty).Trim();
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionEditClanInfo))
            { AbortClan(header.Seq, "คุณไม่มีสิทธิ์เปลี่ยนชื่อเผ่า"); return; }
            if (name.Length == 0 || name.Length > 32 || name.Any(char.IsControl) ||
                _clanRegistry.FindByName(name, clan.Id) != null)
            { AbortClan(header.Seq, "ชื่อเผ่าไม่ถูกต้องหรือมีผู้ใช้ชื่อนี้แล้ว"); return; }

            string oldName = clan.Name;
            clan.Name = name;
            if (!SaveClanRegistry())
            {
                clan.Name = oldName;
                AbortClan(header.Seq, "บันทึกชื่อเผ่าไม่สำเร็จ");
                return;
            }
            UpdateClanNameOnMembers(clan);
            Send(new OK(), header.Seq);
        });

        // SetClanInfo (3699) — ป้ายประกาศ (Notice) + คำแนะนำเผ่า (Intro)
        // client/ClanSystem.cs:433-451 SetClanComment ← เรียกจากปุ่มส่งของกระดานสองอัน
        // (client/Durango.UI/ClanInfoPage.cs:155-168 Intro · :170-181 Notice — ผูกปุ่มไว้ที่ :91,:93)
        // .All → onResult(false) จะคาโหมดแก้ไขไว้ให้ผู้เล่นเห็นว่าไม่ได้บันทึก — ถูกต้องแล้ว
        _connection.Recv(delegate(SetClanInfo msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionEditClanInfo))
            { AbortClan(header.Seq, "คุณไม่มีสิทธิ์แก้ไขข้อมูลเผ่า"); return; }

            string oldNotice = clan.Notice;
            string oldIntro = clan.Intro;
            clan.Notice = msg.Notice ?? string.Empty;
            clan.Intro = msg.Intro ?? string.Empty;
            if (!SaveClanRegistry())
            {
                clan.Notice = oldNotice;
                clan.Intro = oldIntro;
                AbortClan(header.Seq, "บันทึกข้อมูลเผ่าไม่สำเร็จ");
                return;
            }
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // SetClanEmblem (3695) — ตราเผ่า (ส่งมาเป็น byte[]) · client/ClanSystem.cs:520-533
        // รอ .On<OK> อย่างเดียว (ไม่มี .All) ⇒ ตอบ Abort = ไม่มีอะไรถูกเรียกต่อ
        // ผู้เล่นเห็นข้อความจาก DefaultAbortHandler แทน
        _connection.Recv(delegate(SetClanEmblem msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังเปลี่ยนตราเผ่าไม่ได้" }, header.Seq);
        });

        // KickClanMember (3661) — เตะสมาชิกออกจากเผ่า · client/ClanSystem.cs:578-590
        _connection.Recv(delegate(KickClanMember msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionApproveMember) ||
                !clan.Members.TryGetValue(msg.EntityId ?? string.Empty, out int targetRole))
            { AbortClan(header.Seq, "ไม่พบสมาชิกหรือคุณไม่มีสิทธิ์จัดการสมาชิก"); return; }
            if (msg.EntityId == EntityId || !CanManageRole(clan, targetRole))
            { AbortClan(header.Seq, "ไม่สามารถเตะสมาชิกที่มีตำแหน่งเท่ากันหรือสูงกว่าได้"); return; }

            PlayerContext target = _resolvePlayerContext?.Invoke(msg.EntityId);
            if (target == null) { AbortClan(header.Seq, "ไม่พบข้อมูลตัวละครของสมาชิก"); return; }
            clan.Members.Remove(msg.EntityId);
            if (!SaveClanRegistry())
            {
                clan.Members[msg.EntityId] = targetRole;
                AbortClan(header.Seq, "บันทึกการเปลี่ยนสมาชิกไม่สำเร็จ");
                return;
            }
            SetClanMember(target, string.Empty, string.Empty, -1, string.Empty);
            PersistAndNotifyClanMember(target);
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // SetClanMemberRole (3662) — ย้ายตำแหน่งสมาชิก · client/ClanSystem.cs:678-692
        // (TargetId + RoleId) รอ .On<OK> แล้วค่อย RefreshPlayerClan
        _connection.Recv(delegate(SetClanMemberRole msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            string targetId = msg.TargetId ?? string.Empty;
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionPromoteMember) ||
                !clan.Members.TryGetValue(targetId, out int oldRole) ||
                !clan.RoleInfos.TryGetValue(msg.RoleId, out ClanRoleRecord newRole))
            { AbortClan(header.Seq, "ไม่พบสมาชิกหรือตำแหน่งที่เลือก"); return; }
            if (targetId == EntityId || !CanManageRole(clan, oldRole) ||
                newRole.UserType == 1 || newRole.Grade >= CurrentRoleGrade(clan))
            { AbortClan(header.Seq, "ไม่สามารถกำหนดตำแหน่งที่เท่ากันหรือสูงกว่าได้"); return; }
            PlayerContext target = _resolvePlayerContext?.Invoke(targetId);
            if (target == null) { AbortClan(header.Seq, "ไม่พบข้อมูลตัวละครของสมาชิก"); return; }

            clan.Members[targetId] = msg.RoleId;
            if (!SaveClanRegistry())
            {
                clan.Members[targetId] = oldRole;
                AbortClan(header.Seq, "บันทึกตำแหน่งสมาชิกไม่สำเร็จ");
                return;
            }
            SetClanMember(target, clan.Id, clan.Name, msg.RoleId, string.Empty);
            PersistAndNotifyClanMember(target);
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // ── กลุ่มที่ 1ข: จัดการ "ตำแหน่ง" (role) ในเผ่า — หน้าต่างตั้งค่าตำแหน่ง ────────────
        // ทั้งสามตัวนี้ฝั่งเกมยิงจาก client/Durango.UI/ClanRoleManageGroup.cs (ผูก event ที่ :32-34)
        // และ **รอคำตอบทุกตัว** ผ่าน .All(...) ⇒ ไม่ลงทะเบียน = เซิร์ฟเงียบสนิท = callback
        // ไม่ถูกเรียกเลย ซึ่งอันตรายกว่าตอบล้มเหลว (ดูหมายเหตุ SetMemberRoleInfo ข้างล่าง)

        // SetMemberRoleGrades (792252) — ลากสลับลำดับชั้นของตำแหน่ง
        // ฟิลด์จริง (server/GameCode/Messages/SetMemberRoleGrades.cs:9): RoleOrder[] RoleOrders
        //   (RoleOrder = RoleId + Grade — server/GameCode/Messages/RoleOrder.cs:7-9)
        // จุดยิง: client/Durango.UI/ClanRoleManageGroup.cs:87-90 OnUpdateRoleOrder
        //         → client/ClanSystem.cs:603-633 .All → onResult(IsSuccess) + RefreshPlayerClan
        //         (ที่นี่ส่ง onResult = null มา ⇒ ล้มเหลวแล้วเงียบ ไม่มี UI ค้าง)
        _connection.Recv(delegate(SetMemberRoleGrades msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังจัดลำดับตำแหน่งในเผ่าไม่ได้" }, header.Seq);
        });

        // SetMemberRoleInfo (3681) — แก้ชื่อ/สิทธิ์ของตำแหน่ง
        // ฟิลด์จริง (server/GameCode/Messages/SetMemberRoleInfo.cs:9-11): int RoleId · MemberRole Info
        // จุดยิง: client/Durango.UI/ClanRoleManageGroup.cs:92-107 OnChangeRole
        //         → client/ClanSystem.cs:636-654 .All → onResult(IsSuccess) + RefreshPlayerClan
        // ⚠️ ตัวนี้ "ห้ามเงียบ" เด็ดขาด: ClanRoleManageGroup.cs:98 ตั้ง _isModifying = true ก่อนยิง
        //    แล้วปลดล็อกกลับเป็น false ได้ที่เดียวคือ :101 ซึ่งอยู่ใน callback ของคำตอบ
        //    ⇒ ไม่ตอบ = _isModifying ค้าง true ตลอดกาล → :94 ดีดออกทุกครั้ง → ผู้เล่นแก้ตำแหน่ง
        //      ไม่ได้อีกเลยจนกว่าจะปิดเกม (ตอบ Abort = IsSuccess false แต่ callback ยังทำงาน ปลดล็อกได้)
        _connection.Recv(delegate(SetMemberRoleInfo msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังแก้ไขตำแหน่งในเผ่าไม่ได้" }, header.Seq);
        });

        // RemoveMemberRole (792253) — ลบตำแหน่งทิ้ง แล้วย้ายคนในตำแหน่งนั้นไปตำแหน่งอื่น
        // ฟิลด์จริง (server/GameCode/Messages/RemoveMemberRole.cs:9-11): int RoleId · int MoveToRoleId
        // จุดยิง: client/Durango.UI/ClanRoleManageGroup.cs:109+ OnRemoveRole (:158 หลังเลือกปลายทาง)
        //         → client/ClanSystem.cs:657-676 .All → onResult(IsSuccess) + RefreshPlayerClan
        _connection.Recv(delegate(RemoveMemberRole msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังลบตำแหน่งในเผ่าไม่ได้" }, header.Seq);
        });

        // ℹ️ GetClanEstateLicense (3697) **ไม่ต้องมี handler** — ตรวจทั้ง client/ แล้วไม่มีจุดไหน
        //    ส่งมันออกมาเลย (เจอแต่ตัวนิยาม client/Messages/GetClanEstateLicense.cs) = message ตายแล้ว
        //    ส่วนใบอนุญาตที่ดินของเผ่าเป็นงานของ server/Core/Player.Estate.cs ไม่ใช่ไฟล์นี้

        // InviteToClan (3660) — ชวนคนที่ยืนอยู่ตรงหน้าเข้าเผ่า
        // ยิงจากเมนูปฏิสัมพันธ์ Interaction.InviteToClan (client/ClanSystem.cs:59-66 → :592-601)
        // รอ .On<OK> เพื่อเด้งป้าย "ชวน <ชื่อ> เข้าเผ่าแล้ว"
        _connection.Recv(delegate(InviteToClan msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังชวนคนเข้าเผ่าไม่ได้" }, header.Seq);
        });

        // ApproveClanApplier (3657) — รับใบสมัครเข้าเผ่า · client/ClanSystem.cs:498-507
        // .All เรียก RefreshPlayerClan() ทุกกรณี (ไม่สนสำเร็จหรือไม่) ⇒ ตอบ Abort ปลอดภัย
        _connection.Recv(delegate(ApproveClanApplier msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            string targetId = msg.EntityId ?? string.Empty;
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionApproveMember) ||
                !clan.Appliers.Contains(targetId, StringComparer.Ordinal))
            { AbortClan(header.Seq, "ไม่พบใบสมัครหรือคุณไม่มีสิทธิ์อนุมัติ"); return; }
            if (clan.MemberCount >= clan.Capacity || clan.Members.ContainsKey(targetId))
            { AbortClan(header.Seq, "เผ่าเต็มแล้วหรือผู้สมัครเป็นสมาชิกอยู่แล้ว"); return; }
            PlayerContext target = _resolvePlayerContext?.Invoke(targetId);
            if (target == null) { AbortClan(header.Seq, "ไม่พบข้อมูลตัวละครของผู้สมัคร"); return; }
            if (!string.IsNullOrEmpty(target.AppearPlayer.Member.ClanId))
            { AbortClan(header.Seq, "ผู้สมัครเป็นสมาชิกของเผ่าอื่นอยู่แล้ว"); return; }

            clan.Appliers.Remove(targetId);
            clan.Members[targetId] = ClanRecord.MemberRoleId;
            if (!SaveClanRegistry())
            {
                clan.Members.Remove(targetId);
                clan.Appliers.Add(targetId);
                AbortClan(header.Seq, "บันทึกการอนุมัติไม่สำเร็จ");
                return;
            }
            SetClanMember(target, clan.Id, clan.Name, ClanRecord.MemberRoleId, string.Empty);
            PersistAndNotifyClanMember(target);
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // DropClanApplier (3659) — ปฏิเสธใบสมัครเข้าเผ่า · client/ClanSystem.cs:509-518
        _connection.Recv(delegate(DropClanApplier msg, PacketHeader header)
        {
            ClanRecord clan = CurrentClan;
            string targetId = msg.EntityId ?? string.Empty;
            if (clan == null || !HasClanPermission(clan, ClanRecord.PermissionApproveMember) ||
                !clan.Appliers.Remove(targetId))
            { AbortClan(header.Seq, "ไม่พบใบสมัครหรือคุณไม่มีสิทธิ์จัดการใบสมัคร"); return; }
            if (!SaveClanRegistry())
            {
                clan.Appliers.Add(targetId);
                AbortClan(header.Seq, "บันทึกการปฏิเสธใบสมัครไม่สำเร็จ");
                return;
            }
            PlayerContext target = _resolvePlayerContext?.Invoke(targetId);
            if (target != null)
            {
                SetClanMember(target, string.Empty, string.Empty, -1, string.Empty);
                PersistAndNotifyClanMember(target);
            }
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // CancelClanJoinRequest (1923487521) — ผู้เล่นถอนใบสมัครที่ยื่นค้างไว้เอง
        // client/ClanSystem.cs:734-743 CancelWaitingClan รอ .On<OK> เพื่อเด้งป้ายยืนยัน
        // ⚠️ ยิงได้ก็ต่อเมื่อ WaitingClan ไม่ว่าง ซึ่งของเราไม่มีทางเกิด (ไม่มีเส้น /clans)
        _connection.Recv(delegate(CancelClanJoinRequest msg, PacketHeader header)
        {
            ClanRecord clan = _clanRegistry?.Find(CurrentMember.ApplyingClanId);
            if (clan == null || !clan.Appliers.Remove(EntityId))
            { AbortClan(header.Seq, "ไม่พบใบสมัครที่ต้องการยกเลิก"); return; }
            if (!SaveClanRegistry())
            {
                clan.Appliers.Add(EntityId);
                AbortClan(header.Seq, "บันทึกการยกเลิกใบสมัครไม่สำเร็จ");
                return;
            }
            SetClanMember(_context, string.Empty, string.Empty, -1, string.Empty);
            NotifyCurrentClanMemberChanged();
            NotifyClanMembers(clan);
            Send(new OK(), header.Seq);
        });

        // ── กลุ่มที่ 2: คลังเงินเผ่า ──────────────────────────────────────────────────

        // GetClanFund (3678) — ขอยอดคลังเงินเผ่า · client/ClanSystem.cs:395-405
        // รอ .On<Costs> (TypeCode 4024) ⇒ เป็น "คำถาม" ไม่ใช่การกระทำ ⇒ ตอบโครงว่างที่ถูกชนิด
        // จุดเรียก: ClanInfoPage.cs:152 (หน้าเผ่า) · EstateGridGroup.cs:656 (ซื้อที่ดินด้วยเงินเผ่า)
        //           PresetCurrencyWidget.cs:173 (ป้ายยอดเงิน)
        // ทั้งสามจุดเป็น callback ทางเดียว ไม่ตอบ = ป้ายยอดเงินค้างเป็นค่าเดิมตลอด
        // ⚠️ ห้ามแต่งยอดเงิน — Costs ว่าง = คลังเผ่าว่าง (ซึ่งเป็นความจริง เพราะไม่มีคลัง)
        //    ฝั่งเกม Unpack สร้าง Dictionary ว่างให้เองเสมอ (client/Messages/Costs.cs:37-52)
        //    ⇒ ส่ง _Costs = null ได้ ตัว Pack แปลงเป็น map ขนาด 0 ให้ (Messages/Costs.cs:23-27)
        // หมายเหตุ: ClanSystem.GetClanFund ยิงเฉพาะตอน PlayerClan != null ⇒ ในทางปฏิบัติ
        //           ยังมาไม่ถึงจนกว่าจะมีเผ่าจริง แต่ลงทะเบียนไว้ให้ครบชนิด
        // Creation is free in this server build; the client still needs a selectable currency row, so return TStone => 0.
        _connection.Recv(delegate(GetClanCreationCosts msg, PacketHeader header)
        {
            // ClanMakePage builds its selectable currency buttons from Costs._Costs.
            // An empty map creates zero buttons, so the client cannot reach MakeClan.
            // This server uses TStone as its only supported wallet currency; zero is the
            // explicitly free creation policy for this build.
            Console.WriteLine($"[clan] GetClanCreationCosts requested by {EntityId}; returning free TStone option (0)");
            Send(new Costs
            {
                _Costs = new Dictionary<Shared.Economy.Currency, long>
                {
                    [Shared.Economy.Currency.TStone] = 0L
                }
            }, header.Seq);
        });

        _connection.Recv(delegate(GetClanFund msg, PacketHeader header)
        {
            Send(new Costs(), header.Seq);
        });

        // DonateToClanFund (3679) — บริจาคเงิน (TStone) เข้าคลังเผ่า
        // client/Durango.UI/ClanInfoPage.cs:383-401 ตรวจยอดเงินในกระเป๋าเองก่อน แล้วยิงมา
        // พร้อม Costs แล้วรอ .On<Costs> เพื่อเอายอดคลังใหม่ไปแสดง
        // ⇒ เป็น "การกระทำ" ที่ทำจริงไม่ได้ (ไม่มีคลังเผ่า) ⇒ Abort — สำคัญมากที่ต้องไม่ตอบ
        //   Costs กลับไป เพราะจะกลายเป็นว่าผู้เล่นเห็นยอดคลังขยับทั้งที่ไม่มีอะไรเกิดขึ้น
        //   (เงินในกระเป๋าฝั่งเซิร์ฟไม่ถูกหัก เพราะเราไม่ได้แตะ Wallet เลย — ถูกต้องแล้ว)
        _connection.Recv(delegate(DonateToClanFund msg, PacketHeader header)
        {
            Send(new Abort { Text = "เซิร์ฟเวอร์นี้ยังไม่เปิดระบบเผ่า จึงยังบริจาคเข้าคลังเผ่าไม่ได้" }, header.Seq);
        });

        // ── กลุ่มที่ 3: ของรางวัล/บัฟของเผ่า (ยิงมาแบบไม่รอคำตอบ) ─────────────────────

        // RequestClanRewards (3706) — ขอรับของรางวัลระดับเผ่า · client/ClanSystem.cs:295-303
        // ⚠️ ฝั่งเกม `Connections.Frontend.Send(default(RequestClanRewards))` **ไม่มี .On และ
        //    ไม่มี global handler ของผลลัพธ์เลย** (ไล่ทั้ง client แล้วไม่เจอตัวรับ)
        //    มันถูกเรียกจาก push ClanRewardsUpdated(3705) ที่มาทาง Radiotower เท่านั้น
        //    ⇒ ของจริงคือเซิร์ฟหยอดของเข้ากระเป๋า/กล่องจดหมาย ไม่ได้ตอบ message กลับ
        // เราไม่มีเผ่า ⇒ ไม่มีรางวัลให้ ⇒ **ห้ามแจกของมั่ว** รับไว้เฉย ๆ กัน log "ไม่มี handler"
        // (และเราไม่เคยส่ง ClanRewardsUpdated ⇒ ในทางปฏิบัติตัวนี้จะไม่ถูกยิงมาเลย)
        _connection.Recv(delegate(RequestClanRewards msg, PacketHeader header)
        {
        });

        // RequestClanStatusEffects (3704) — ขอบัฟ (status effect) ที่ได้จากเผ่า
        // client/ClanSystem.cs:305-313 ยิงแบบไม่รอคำตอบเช่นกัน ตัวรับจริงคือ global
        // Connections.Frontend.On<Messages.StatusEffects> (client/StatusEffectSystem.cs:29)
        // ⚠️ ห้าม push StatusEffects เปล่ากลับไป — client/Durango.Logic/StatusEffects.cs
        //    แทนที่ list ทั้งก้อนต่อ 1 EntityId (ดูคอมเมนต์ที่ server/Core/Player.cs:310-315)
        //    ⇒ ส่งชุดว่างจะไปล้างบัฟจริงของผู้เล่น (อาหาร/ไฟ/สภาพอากาศ) ทิ้งหมด
        // เราไม่มีบัฟเผ่า ⇒ ไม่ต้องส่งอะไร ชุดบัฟที่ถูกต้องถูกส่งอยู่แล้วโดย SendStatusEffects()
        // (server/Core/Player.cs:681) ⇒ รับไว้เฉย ๆ กัน log
        _connection.Recv(delegate(RequestClanStatusEffects msg, PacketHeader header)
        {
        });

        // ── กลุ่มที่ 4: ช่องแชทเผ่า (มาทางสาย Radiotower — ดูหมายเหตุหัวไฟล์) ──────────

        // ToggleClanNotification (4025) — ผู้เล่นกดเปิด/ปิดแจ้งเตือนแชทช่องเผ่า
        // client/SocialSystem.cs:1224-1232 ToggleClanPush: สลับค่าในเครื่องก่อน แล้วส่งทั้งแมป
        // มาให้เซิร์ฟจำ **ไม่รอคำตอบ** ⇒ ห้ามตอบอะไรกลับ แค่จำไว้
        _connection.Recv(delegate(ToggleClanNotification msg, PacketHeader header)
        {
            _clanChannelNotifications = msg.ChannelNotificationsEnabled;
            // [7 ก.ย. 2026] เซฟลงไฟล์ผู้เล่นด้วย — เดิมอยู่แต่ในหน่วยความจำ ออกเกมแล้วค่าหาย
            var saved = new Dictionary<int, bool>();
            if (msg.ChannelNotificationsEnabled != null)
            {
                foreach (var pair in msg.ChannelNotificationsEnabled)
                {
                    saved[(int)pair.Key] = pair.Value;
                }
            }
            _context.ClanChannelNotifications = saved;
            OnContextChanged();
        });

        // GetClanNotificationEnabled (4027) — ถามค่าที่จำไว้ ตอนต่อห้องแชทติดใหม่
        // client/SocialSystem.cs:395-398 (ในสาย ConnectionHelper_Ready) รอ **.On<ToggleClanNotification>**
        // แล้วเอา msg.ChannelNotificationsEnabled ไปวางทับ _clanChannelPushEnabled ตรง ๆ
        // ⇒ ต้องตอบด้วยชนิด ToggleClanNotification (ไม่ใช่ OK) และ **ห้ามส่งแมปเป็น null**
        //    เพราะ SocialSystem.cs:1227 และ :1243 เรียก .Get(key, false) บนตัวนั้นทันที
        //    (ค่าตั้งต้นฝั่งเกมเป็น Dictionary ว่างอยู่แล้ว — SocialSystem.cs:179 — ถ้าเราส่ง null ไปทับจะพัง)
        _connection.Recv(delegate(GetClanNotificationEnabled msg, PacketHeader header)
        {
            // เพิ่งต่อเข้ามา — กู้ค่าจากไฟล์เซฟก่อนตอบ
            if (_clanChannelNotifications == null && _context.ClanChannelNotifications is { Count: > 0 })
            {
                var restored = new Dictionary<ChannelType, bool>();
                foreach (var pair in _context.ClanChannelNotifications)
                {
                    restored[(ChannelType)pair.Key] = pair.Value;
                }
                _clanChannelNotifications = restored;
            }
            Send(new ToggleClanNotification
            {
                ChannelNotificationsEnabled = _clanChannelNotifications ?? new Dictionary<ChannelType, bool>()
            }, header.Seq);
        });

        // ResubscribeClanChannel (24) — สมัครช่องแชทเผ่าใหม่หลังเปลี่ยนเผ่า
        // client/SocialSystem.cs:1334-1343 ClanChanged: หน่วง 10 วินาทีแล้วยิง **ไม่รอคำตอบ**
        // เราไม่มีระบบช่องแชทแยกตามเผ่า (SayInExclusiveChannel ของเรากระจายทั้งโลก —
        // server/Core/Player.cs:438-448) ⇒ รับไว้เฉย ๆ กัน log "ไม่มี handler"
        _connection.Recv(delegate(ResubscribeClanChannel msg, PacketHeader header)
        {
        });
    }

    private Member CurrentMember => _context.AppearPlayer.Member;

    private ClanRecord CurrentClan => _clanRegistry?.Find(CurrentMember.ClanId);

    private int CurrentRoleGrade(ClanRecord clan)
    {
        if (clan == null || !clan.Members.TryGetValue(EntityId, out int roleId) ||
            !clan.RoleInfos.TryGetValue(roleId, out ClanRoleRecord role))
            return -1;
        return role.Grade;
    }

    private bool HasClanPermission(ClanRecord clan, int permission)
    {
        if (clan == null || !clan.Members.TryGetValue(EntityId, out int roleId) ||
            !clan.RoleInfos.TryGetValue(roleId, out ClanRoleRecord role))
            return false;
        return role.UserType == 1 || (role.Permissions & permission) == permission;
    }

    private bool CanManageRole(ClanRecord clan, int targetRoleId)
    {
        if (clan == null || !clan.RoleInfos.TryGetValue(targetRoleId, out ClanRoleRecord targetRole))
            return false;
        return CurrentRoleGrade(clan) > targetRole.Grade;
    }

    private bool SaveClanRegistry()
    {
        if (_clanRegistry == null) return false;
        try { return _clanRegistry.Save(); }
        catch (Exception e)
        {
            Console.WriteLine("[clan] save failed: " + e.Message);
            return false;
        }
    }

    private void AbortClan(uint seq, string message)
    {
        Send(new Abort { Text = message ?? string.Empty }, seq);
    }

    private static void SetClanMember(PlayerContext context, string clanId, string clanName,
        int roleId, string applyingClanId)
    {
        if (context == null) return;
        AppearPlayer appear = context.AppearPlayer;
        Member member = appear.Member;
        member.EntityId = context.EntityId;
        member.ClanId = clanId ?? string.Empty;
        member.ClanName = clanName ?? string.Empty;
        member.RoleId = roleId;
        member.ApplyingClanId = applyingClanId ?? string.Empty;
        appear.Member = member;
        context.AppearPlayer = appear;
    }

    private void NotifyCurrentClanMemberChanged()
    {
        OnContextChanged();
        Send(CurrentMember);
        Send(new ClanInfoUpdated());
    }

    private void PersistAndNotifyClanMember(PlayerContext context)
    {
        if (context == null) return;
        try
        {
            context.Save();
        }
        catch (Exception e)
        {
            Console.WriteLine("[clan] player member save failed: " + e.Message);
        }
        _notifyPlayerMember?.Invoke(context.EntityId, context.AppearPlayer.Member);
    }

    private void NotifyClanMembers(ClanRecord clan)
    {
        if (clan == null || _notifyPlayerMember == null) return;
        foreach (string entityId in clan.Members.Keys.Concat(clan.Appliers).Distinct(StringComparer.Ordinal))
        {
            PlayerContext context = _resolvePlayerContext?.Invoke(entityId);
            if (context != null)
                _notifyPlayerMember(entityId, context.AppearPlayer.Member);
        }
    }

    private void UpdateClanNameOnMembers(ClanRecord clan)
    {
        foreach (string entityId in clan.Members.Keys)
        {
            PlayerContext context = _resolvePlayerContext?.Invoke(entityId);
            if (context == null) continue;
            SetClanMember(context, clan.Id, clan.Name, clan.Members[entityId], string.Empty);
            PersistAndNotifyClanMember(context);
        }
    }
}
