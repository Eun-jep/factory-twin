"""제어 기능 시험: 쓰기(0x06/0x10), 안전 인터록, 하트비트.

    python -m unittest tests.test_control -v

설계 규칙은 docs/CSHARP_PLAN.md. 핵심은 "설비 쪽이 최종으로 검증한다" 이다:
HMI가 아무 값이나 보내도 설비가 거절해야 한다.
"""
import socket
import struct
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "simulator"))

import robot_sim as rs  # noqa: E402
from modbus_sim import SimServer, handle_pdu  # noqa: E402


def make(**kw):
    kw.setdefault("seed", 1)
    kw.setdefault("box_interval", (0.5, 0.5))
    return rs.RobotSim("T", **kw)


def run(sim, seconds, dt=0.1):
    for _ in range(int(round(seconds / dt))):
        sim.step(dt)


def run_until(sim, cond, limit=60.0, dt=0.1):
    for _ in range(int(limit / dt)):
        if cond(sim):
            return True
        sim.step(dt)
    return cond(sim)


class DefaultsTest(unittest.TestCase):
    def test_all_registers_shape_and_defaults(self):
        sim = make()
        regs = sim.all_registers()
        self.assertEqual(len(regs), rs.TOTAL_REGISTER_COUNT)
        self.assertEqual(regs[:rs.REGISTER_COUNT], sim.registers())      # 앞 10개는 그대로
        self.assertEqual(regs[rs.REG_COMMAND], 0)
        self.assertEqual(regs[rs.REG_SPEED], rs.CONVEYOR_SPEED)
        self.assertEqual(regs[rs.REG_MODE], rs.MODE_AUTO)
        self.assertEqual(regs[rs.REG_REJECT], rs.REJECT_NONE)
        self.assertEqual(regs[rs.REG_HEARTBEAT], 0)
        self.assertEqual(regs[rs.REG_MACHINE_STATE], rs.MACHINE_RUNNING)

    def test_runs_automatically_without_any_command_or_heartbeat(self):
        sim = make()                         # 수집기만 쓰는 기존 사용 방식은 그대로 돌아야 한다
        run(sim, 30)
        self.assertGreaterEqual(sim.count, 2)
        self.assertFalse(sim.heartbeat_lost)


class WriteAddressTest(unittest.TestCase):
    def test_monitoring_registers_and_reject_register_are_read_only(self):
        for addr in list(range(0, 10)) + [rs.REG_REJECT, rs.REG_MACHINE_STATE]:
            sim = make()
            self.assertEqual(sim.write_register(addr, 1), rs.EXC_ILLEGAL_ADDRESS, addr)

    def test_unknown_address_rejected(self):
        self.assertEqual(make().write_register(15, 1), rs.EXC_ILLEGAL_ADDRESS)
        self.assertEqual(make().write_register(500, 1), rs.EXC_ILLEGAL_ADDRESS)

    def test_value_out_of_range_rejected_and_reason_recorded(self):
        for addr, bad in [(rs.REG_COMMAND, 5), (rs.REG_SPEED, 801), (rs.REG_MODE, 2)]:   # 숫자를 직접 적어 상수 변경도 잡는다
            sim = make()
            self.assertEqual(sim.write_register(addr, bad), rs.EXC_ILLEGAL_VALUE, (addr, bad))
            self.assertEqual(sim.reject_reason, rs.REJECT_RANGE)

    def test_value_larger_than_16_bits_rejected(self):
        self.assertEqual(make().check_write(rs.REG_SPEED, 0x10000), rs.EXC_ILLEGAL_VALUE)
        self.assertEqual(make().check_write(rs.REG_SPEED, -1), rs.EXC_ILLEGAL_VALUE)

    def test_speed_limit_boundary(self):
        sim = make()
        sim.speed = 600
        self.assertEqual(sim.write_register(rs.REG_SPEED, 800), 0)     # 800은 허용
        self.assertEqual(sim.speed, 800)
        self.assertEqual(sim.write_register(rs.REG_SPEED, 801), rs.EXC_ILLEGAL_VALUE)   # 801은 거절
        self.assertEqual(sim.speed, 800)


class EmergencyStopTest(unittest.TestCase):
    def test_estop_stops_motion_immediately_and_conveyor_reads_zero(self):
        sim = make()
        self.assertTrue(run_until(sim, lambda s: s.phase == rs.PHASE_MOVE))
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP), 0)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)
        self.assertEqual(sim.registers()[rs.REG_CONVEYOR], 0)
        count = sim.count
        run(sim, 20)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)
        self.assertEqual(sim.count, count)               # 비상정지 중에는 생산하지 않는다

    def test_estop_accepted_in_every_state(self):
        for setup in (lambda s: None,
                      lambda s: setattr(s, "temp", 85.0),                       # 과열 이상 중
                      lambda s: s.write_register(rs.REG_MODE, rs.MODE_MANUAL),  # 수동 모드
                      lambda s: s.write_register(rs.REG_COMMAND, rs.CMD_STOP)):  # 이미 정지
            sim = make()
            setup(sim)
            sim.step(0.1)
            self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP), 0)
            self.assertTrue(sim.estopped)

    def test_start_refused_after_estop_until_reset(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), rs.EXC_DEVICE_FAILURE)
        self.assertEqual(sim.reject_reason, rs.REJECT_ESTOP)
        self.assertTrue(sim.estopped)
        self.assertFalse(sim.running)

    def test_reset_alone_does_not_resume_then_start_does(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_RESET), 0)
        self.assertFalse(sim.estopped)
        run(sim, 15)
        self.assertEqual(sim.count, 0)                   # 리셋만으로는 돌지 않는다
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), 0)
        run(sim, 20)
        self.assertGreaterEqual(sim.count, 1)

    def test_reset_without_estop_refused(self):
        sim = make()
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_RESET), rs.EXC_DEVICE_FAILURE)
        self.assertEqual(sim.reject_reason, rs.REJECT_NOT_ESTOP)

    def test_estop_latches_through_temperature_recovery(self):
        sim = make(heat_rate=5.0, cool_rate=5.0)
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        run(sim, 30)
        self.assertTrue(sim.estopped)                    # 시간이 지나도 저절로 풀리지 않는다


class MachineStateTest(unittest.TestCase):
    """레지스터 15: 화면이 운전 중/정지/비상정지를 추측하지 않고 그대로 읽는다."""

    def state(self, sim):
        return sim.all_registers()[rs.REG_MACHINE_STATE]

    def test_running_stopped_estop_transitions(self):
        sim = make()
        self.assertEqual(self.state(sim), rs.MACHINE_RUNNING)
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        self.assertEqual(self.state(sim), rs.MACHINE_STOPPED)
        sim.write_register(rs.REG_COMMAND, rs.CMD_START)
        self.assertEqual(self.state(sim), rs.MACHINE_RUNNING)
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        self.assertEqual(self.state(sim), rs.MACHINE_ESTOP)
        sim.write_register(rs.REG_COMMAND, rs.CMD_RESET)
        self.assertEqual(self.state(sim), rs.MACHINE_STOPPED)       # 리셋만으로는 운전 중이 아니다
        sim.write_register(rs.REG_COMMAND, rs.CMD_START)
        self.assertEqual(self.state(sim), rs.MACHINE_RUNNING)

    def test_estop_wins_over_everything(self):
        sim = make()
        sim.write_register(rs.REG_MODE, rs.MODE_MANUAL)
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        self.assertEqual(self.state(sim), rs.MACHINE_ESTOP)

    def test_priority_rules_hold_even_for_states_commands_cannot_reach(self):
        sim = make()
        sim.estopped = True
        sim.running = True                      # 명령으로는 만들 수 없는 조합
        self.assertEqual(self.state(sim), rs.MACHINE_ESTOP)
        sim.estopped = False
        sim.mode = rs.MODE_MANUAL
        self.assertEqual(self.state(sim), rs.MACHINE_STOPPED)

    def test_manual_mode_reads_as_stopped(self):
        sim = make()
        sim.write_register(rs.REG_MODE, rs.MODE_MANUAL)
        self.assertEqual(self.state(sim), rs.MACHINE_STOPPED)

    def test_heartbeat_loss_reads_as_stopped(self):
        sim = make()
        sim.write_register(rs.REG_HEARTBEAT, 1)
        run(sim, 4.0)
        self.assertEqual(self.state(sim), rs.MACHINE_STOPPED)

    def test_state_is_not_changed_by_overheat_alone(self):
        sim = make()
        sim.temp = 85.0
        sim.step(0.1)
        self.assertEqual(sim.status, rs.STATUS_FAULT)
        self.assertEqual(self.state(sim), rs.MACHINE_RUNNING)       # 과열 이상은 상태(health)로 따로 알리고, 운전 의도는 그대로


class DefenseInDepthTest(unittest.TestCase):
    """정상적인 명령 순서로는 도달할 수 없는 상태를 직접 만들어도, 움직임 쪽이 한 번 더 막는지 본다.
    (명령 검사가 언젠가 바뀌어도 위험한 동작이 새어 나오지 않게 하는 두 번째 방어선)"""

    def test_estopped_machine_never_starts_a_cycle_even_if_running_flag_is_set(self):
        sim = make()
        sim.estopped = True
        sim.running = True
        sim.box_waiting = True        # 상자가 이미 와 있는 상태 (비상정지 중에는 새 상자 타이머도 멈추므로 직접 만든다)
        run(sim, 20)
        self.assertEqual(sim.count, 0)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)

    def test_manual_mode_never_starts_a_cycle_even_if_running_flag_is_set(self):
        sim = make()
        sim.mode = rs.MODE_MANUAL
        sim.running = True
        run(sim, 20)
        self.assertEqual(sim.count, 0)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)


class StartStopTest(unittest.TestCase):
    def test_stop_finishes_current_cycle_then_idles(self):
        sim = make()
        self.assertTrue(run_until(sim, lambda s: s.phase == rs.PHASE_MOVE))
        before = sim.count
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_STOP), 0)
        run(sim, 15)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)
        self.assertEqual(sim.count, before + 1)          # 하던 사이클은 끝낸다
        run(sim, 15)
        self.assertEqual(sim.count, before + 1)          # 새 사이클은 시작하지 않는다

    def test_start_resumes_after_stop(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        run(sim, 10)
        self.assertEqual(sim.count, 0)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), 0)
        run(sim, 20)
        self.assertGreaterEqual(sim.count, 1)

    def test_start_refused_while_overheated(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        sim.temp = 85.0
        sim.step(0.1)
        self.assertEqual(sim.status, rs.STATUS_FAULT)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), rs.EXC_DEVICE_FAILURE)
        self.assertEqual(sim.reject_reason, rs.REJECT_FAULT)
        self.assertFalse(sim.running)

    def test_start_accepted_after_cooling(self):
        sim = make(cool_rate=5.0)
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        sim.temp = 85.0
        run(sim, 10)
        self.assertNotEqual(sim.status, rs.STATUS_FAULT)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), 0)

    def test_accepted_command_clears_previous_reject_reason(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_RESET)             # 거절 -> 사유 6
        self.assertEqual(sim.reject_reason, rs.REJECT_NOT_ESTOP)
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        self.assertEqual(sim.reject_reason, rs.REJECT_NONE)

    def test_command_register_reads_zero_after_processing(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_STOP)
        self.assertEqual(sim.all_registers()[rs.REG_COMMAND], 0)


class ModeTest(unittest.TestCase):
    def test_manual_mode_stops_auto_cycles_and_refuses_start(self):
        sim = make()
        self.assertEqual(sim.write_register(rs.REG_MODE, rs.MODE_MANUAL), 0)
        run(sim, 15)
        self.assertEqual(sim.count, 0)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), rs.EXC_DEVICE_FAILURE)
        self.assertEqual(sim.reject_reason, rs.REJECT_MANUAL)

    def test_back_to_auto_needs_explicit_start(self):
        sim = make()
        sim.write_register(rs.REG_MODE, rs.MODE_MANUAL)
        sim.write_register(rs.REG_MODE, rs.MODE_AUTO)
        run(sim, 10)
        self.assertEqual(sim.count, 0)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), 0)
        run(sim, 20)
        self.assertGreaterEqual(sim.count, 1)


class SpeedTest(unittest.TestCase):
    def test_speed_is_reflected_in_conveyor_register(self):
        sim = make()
        self.assertEqual(sim.write_register(rs.REG_SPEED, 700), 0)
        self.assertEqual(sim.registers()[rs.REG_CONVEYOR], 700)

    def test_large_step_refused_small_step_accepted(self):
        sim = make()                                      # 현재 500
        self.assertEqual(sim.write_register(rs.REG_SPEED, 800), 0)   # +300은 허용(경계)
        sim2 = make()
        sim2.speed = 400
        self.assertEqual(sim2.write_register(rs.REG_SPEED, 800), rs.EXC_DEVICE_FAILURE)  # +400
        self.assertEqual(sim2.reject_reason, rs.REJECT_SPEED_STEP)
        self.assertEqual(sim2.speed, 400)                 # 거절되면 값이 바뀌지 않는다
        self.assertEqual(sim2.write_register(rs.REG_SPEED, 100), 0)  # -300은 허용(경계)
        self.assertEqual(sim.write_register(rs.REG_SPEED, 100), rs.EXC_DEVICE_FAILURE)   # 800 -> 100 = -700

    def test_step_limit_is_exactly_300(self):
        sim = make()
        sim.speed = 300
        self.assertEqual(sim.write_register(rs.REG_SPEED, 601), rs.EXC_DEVICE_FAILURE)   # +301 거절
        self.assertEqual(sim.write_register(rs.REG_SPEED, 600), 0)                       # +300 허용
        self.assertEqual(sim.write_register(rs.REG_SPEED, 299), rs.EXC_DEVICE_FAILURE)   # -301 거절
        self.assertEqual(sim.write_register(rs.REG_SPEED, 300), 0)                       # -300 허용

    def test_speed_changes_how_often_boxes_arrive(self):
        slow, fast = make(box_interval=(5.0, 5.0)), make(box_interval=(5.0, 5.0))
        slow.speed, fast.speed = 250, 800
        slow.write_register(rs.REG_SPEED, 250)
        fast.write_register(rs.REG_SPEED, 800)
        run(slow, 40)
        run(fast, 40)
        self.assertGreater(fast.count, slow.count)

    def test_speed_zero_means_no_new_boxes(self):
        sim = make(box_interval=(1.0, 1.0))
        sim.speed = 200
        sim.write_register(rs.REG_SPEED, 0)
        run(sim, 30)
        self.assertEqual(sim.count, 0)


class HeartbeatTest(unittest.TestCase):
    def test_no_watchdog_before_first_heartbeat(self):
        sim = make()
        run(sim, 30)
        self.assertFalse(sim.heartbeat_lost)
        self.assertTrue(sim.running)

    def test_changing_heartbeat_keeps_machine_running(self):
        sim = make()
        for beat in range(1, 11):
            sim.write_register(rs.REG_HEARTBEAT, beat)
            run(sim, 1.0)
        self.assertFalse(sim.heartbeat_lost)
        self.assertTrue(sim.running)

    def test_silent_hmi_triggers_safe_stop(self):
        sim = make()
        self.assertTrue(run_until(sim, lambda s: s.phase == rs.PHASE_MOVE))
        sim.write_register(rs.REG_HEARTBEAT, 1)
        run(sim, rs.HEARTBEAT_TIMEOUT - 0.5)
        self.assertFalse(sim.heartbeat_lost)              # 아직 시간 안 지남
        run(sim, 1.5)
        self.assertTrue(sim.heartbeat_lost)
        self.assertFalse(sim.running)
        self.assertEqual(sim.phase, rs.PHASE_IDLE)        # 안전 정지는 즉시 멈춘다
        self.assertEqual(sim.reject_reason, rs.REJECT_HEARTBEAT)

    def test_same_value_repeated_does_not_count_as_alive(self):
        sim = make()
        for _ in range(6):
            sim.write_register(rs.REG_HEARTBEAT, 7)       # 멈춘 HMI가 같은 값을 계속 보냄
            run(sim, 1.0)
        self.assertTrue(sim.heartbeat_lost)
        sim.write_register(rs.REG_HEARTBEAT, 7)           # 같은 값을 한 번 더 써도 살아난 것이 아니다
        self.assertTrue(sim.heartbeat_lost)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), rs.EXC_DEVICE_FAILURE)

    def test_start_refused_while_lost_then_allowed_after_heartbeat_returns(self):
        sim = make()
        sim.write_register(rs.REG_HEARTBEAT, 1)
        run(sim, 4.0)
        self.assertTrue(sim.heartbeat_lost)
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), rs.EXC_DEVICE_FAILURE)
        self.assertEqual(sim.reject_reason, rs.REJECT_HEARTBEAT)
        sim.write_register(rs.REG_HEARTBEAT, 2)           # 살아났다
        self.assertFalse(sim.heartbeat_lost)
        self.assertFalse(sim.running)                     # 저절로 다시 돌지는 않는다
        self.assertEqual(sim.write_register(rs.REG_COMMAND, rs.CMD_START), 0)

    def test_heartbeat_write_does_not_erase_reject_reason(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_RESET)  # 거절 사유 6
        sim.write_register(rs.REG_HEARTBEAT, 1)
        sim.write_register(rs.REG_HEARTBEAT, 2)
        self.assertEqual(sim.reject_reason, rs.REJECT_NOT_ESTOP)

    def test_heartbeat_value_is_readable(self):
        sim = make()
        sim.write_register(rs.REG_HEARTBEAT, 4321)
        self.assertEqual(sim.all_registers()[rs.REG_HEARTBEAT], 4321)

    def test_first_heartbeat_of_zero_still_arms_watchdog(self):
        sim = make()
        sim.write_register(rs.REG_HEARTBEAT, 0)           # 처음 값이 0이어도 감시가 시작돼야 한다
        run(sim, 4.0)
        self.assertTrue(sim.heartbeat_lost)


class PduTest(unittest.TestCase):
    def pdu(self, sim, data):
        return handle_pdu(data, sim.all_registers(), sim)

    def test_write_single_echoes_request(self):
        sim = make()
        req = struct.pack(">BHH", 0x06, rs.REG_SPEED, 600)
        self.assertEqual(self.pdu(sim, req), req)
        self.assertEqual(sim.speed, 600)

    def test_write_single_exceptions(self):
        sim = make()
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x06, 3, 1)), bytes([0x86, 0x02]))
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x06, rs.REG_SPEED, 9000)), bytes([0x86, 0x03]))
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x06, rs.REG_COMMAND, rs.CMD_START)),
                         bytes([0x86, 0x04]))

    def test_write_without_sim_is_illegal_function(self):
        req = struct.pack(">BHH", 0x06, rs.REG_SPEED, 600)
        self.assertEqual(handle_pdu(req, make().all_registers()), bytes([0x86, 0x01]))

    def test_write_single_wrong_length_is_illegal_function(self):
        sim = make()
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x06, rs.REG_SPEED, 600) + b"\x00"),
                         bytes([0x86, 0x01]))

    def test_write_multiple_success(self):
        sim = make()
        # 주소 11부터 3개: 속도 700, 모드 자동(0), 거절 사유(읽기 전용)가 아니라 12까지만 -> 2개
        req = struct.pack(">BHHB", 0x10, rs.REG_SPEED, 2, 4) + struct.pack(">HH", 700, rs.MODE_AUTO)
        self.assertEqual(self.pdu(sim, req), struct.pack(">BHH", 0x10, rs.REG_SPEED, 2))
        self.assertEqual(sim.speed, 700)

    def test_write_multiple_bad_framing(self):
        sim = make()
        base = struct.pack(">BHHB", 0x10, rs.REG_SPEED, 2, 4) + struct.pack(">HH", 700, 0)
        self.assertEqual(self.pdu(sim, base[:-1]), bytes([0x90, 0x03]))              # 데이터가 모자람
        self.assertEqual(self.pdu(sim, base + b"\x00"), bytes([0x90, 0x03]))         # 데이터가 남음
        bad_count = struct.pack(">BHHB", 0x10, rs.REG_SPEED, 2, 2) + struct.pack(">HH", 700, 0)
        self.assertEqual(self.pdu(sim, bad_count[:-2]), bytes([0x90, 0x03]))         # 바이트 수가 개수와 안 맞음
        zero = struct.pack(">BHHB", 0x10, rs.REG_SPEED, 0, 0)
        self.assertEqual(self.pdu(sim, zero), bytes([0x90, 0x03]))                   # 개수 0
        self.assertEqual(sim.speed, 500)                                              # 아무것도 적용 안 됨

    def test_write_multiple_validates_everything_before_applying(self):
        sim = make()
        # 첫 값(비상정지)은 문제없지만 둘째 값(속도 9999)이 범위 밖 -> 비상정지도 적용되면 안 된다
        req = struct.pack(">BHHB", 0x10, rs.REG_COMMAND, 2, 4) + struct.pack(">HH", rs.CMD_ESTOP, 9999)
        self.assertEqual(self.pdu(sim, req), bytes([0x90, 0x03]))
        self.assertFalse(sim.estopped)

    def test_write_multiple_over_read_only_address_applies_nothing(self):
        sim = make()
        req = struct.pack(">BHHB", 0x10, 9, 2, 4) + struct.pack(">HH", 1, rs.CMD_ESTOP)   # 9는 읽기 전용
        self.assertEqual(self.pdu(sim, req), bytes([0x90, 0x02]))
        self.assertFalse(sim.estopped)

    def test_write_multiple_stops_at_first_interlock_refusal(self):
        sim = make()
        sim.write_register(rs.REG_COMMAND, rs.CMD_ESTOP)
        # 시작(거절됨) 다음의 속도 값은 적용되지 않는다
        req = struct.pack(">BHHB", 0x10, rs.REG_COMMAND, 2, 4) + struct.pack(">HH", rs.CMD_START, 700)
        self.assertEqual(self.pdu(sim, req), bytes([0x90, 0x04]))
        self.assertEqual(sim.speed, 500)

    def test_read_covers_control_registers_but_not_beyond(self):
        sim = make()
        ok = self.pdu(sim, struct.pack(">BHH", 0x03, 10, 5))
        self.assertEqual(ok[:2], bytes([0x03, 10]))
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x03, 15, 2)), bytes([0x83, 0x02]))   # 레지스터는 0~15
        self.assertEqual(self.pdu(sim, struct.pack(">BHH", 0x03, 15, 1))[:2], bytes([0x03, 2]))


# ---- 실제 소켓으로 ------------------------------------------------------------
def _recv(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            raise ConnectionError("closed")
        data += chunk
    return data


def _call(sock, tid, pdu):
    sock.sendall(struct.pack(">HHHB", tid, 0, len(pdu) + 1, 1) + pdu)
    _tid, _proto, length, _unit = struct.unpack(">HHHB", _recv(sock, 7))
    return _recv(sock, length - 1)


class ServerWriteTest(unittest.TestCase):
    def setUp(self):
        self.server = SimServer(make(), "127.0.0.1", 0)
        self.server.start()
        self.sock = socket.create_connection(("127.0.0.1", self.server.port), timeout=3)
        self.addCleanup(self.server.stop)
        self.addCleanup(self.sock.close)

    def read_control(self):
        pdu = _call(self.sock, 1, struct.pack(">BHH", 0x03, 10, 5))
        return list(struct.unpack(">5H", pdu[2:]))

    def test_estop_over_the_wire_then_read_back(self):
        self.assertEqual(_call(self.sock, 2, struct.pack(">BHH", 0x06, rs.REG_COMMAND, rs.CMD_ESTOP))[0], 0x06)
        refused = _call(self.sock, 3, struct.pack(">BHH", 0x06, rs.REG_COMMAND, rs.CMD_START))
        self.assertEqual(refused, bytes([0x86, 0x04]))
        self.assertEqual(self.read_control()[rs.REG_REJECT - 10], rs.REJECT_ESTOP)
        conveyor = _call(self.sock, 4, struct.pack(">BHH", 0x03, rs.REG_CONVEYOR, 1))
        self.assertEqual(struct.unpack(">H", conveyor[2:])[0], 0)

    def test_two_clients_see_the_same_machine(self):
        other = socket.create_connection(("127.0.0.1", self.server.port), timeout=3)
        self.addCleanup(other.close)
        _call(self.sock, 5, struct.pack(">BHH", 0x06, rs.REG_SPEED, 700))
        pdu = _call(other, 6, struct.pack(">BHH", 0x03, rs.REG_SPEED, 1))
        self.assertEqual(struct.unpack(">H", pdu[2:])[0], 700)

    def test_garbage_write_does_not_kill_connection(self):
        self.assertEqual(_call(self.sock, 7, struct.pack(">BHH", 0x06, 0, 1)), bytes([0x86, 0x02]))
        self.assertEqual(_call(self.sock, 8, struct.pack(">BHH", 0x03, 0, 1))[0], 0x03)   # 계속 응답한다


if __name__ == "__main__":
    unittest.main()
