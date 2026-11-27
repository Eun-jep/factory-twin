"""로봇 팔 1대의 동작을 흉내 내는 모델 (통신과 무관한 순수 로직).

한 사이클: 대기 -> 접근 -> 집기 -> 이동 -> 놓기 -> 복귀
- 컨베이어 센서 앞에 상자가 도착하면(상자 감지) 로봇이 움직이기 시작한다.
- 놓기가 끝나면 생산 카운트가 1 올라간다.
- 온도는 움직일 때 오르고 쉴 때 내린다. 80도 이상이면 정지(이상), 70도 이하로 식으면 복구한다.

step(dt)로 시간을 흘려 보내고, registers()로 현재 상태를 Modbus 레지스터 값으로 읽는다.
"""
from __future__ import annotations

import random

# ---- 레지스터 맵 (Holding Register, 주소는 0부터) -------------------------
REG_JOINT1 = 0      # 관절1 각도, 0.1도 단위
REG_JOINT2 = 1      # 관절2 각도, 0.1도 단위
REG_GRIPPER = 2     # 0 열림, 1 닫힘
REG_PHASE = 3       # 로봇 단계 (아래 PHASE_*)
REG_BOX_SENSOR = 4  # 상자 감지 0/1
REG_COUNT = 5       # 생산 카운트 (누적, 65536에서 0으로 돌아감)
REG_TEMP = 6        # 온도, 0.1도 단위
REG_STATUS = 7      # 0 정상, 1 주의, 2 이상
REG_CYCLE = 8       # 마지막 사이클 시간, 0.1초 단위
REG_CONVEYOR = 9    # 컨베이어 속도, mm/s
REGISTER_COUNT = 10  # 감시용(읽기 전용) 레지스터 0~9. 수집기는 이 구간만 읽는다.

# ---- 제어 레지스터 (10~14, HMI가 쓴다) --------------------------------------
REG_COMMAND = 10     # 쓰기 전용 명령. 처리 후 0으로 읽힌다 (CMD_*)
REG_SPEED = 11       # 컨베이어 속도 설정 mm/s (0~MAX_SPEED)
REG_MODE = 12        # 0 자동, 1 수동
REG_REJECT = 13      # 마지막으로 거절된 이유 (REJECT_*), 읽기 전용
REG_HEARTBEAT = 14   # HMI가 주기적으로 값을 바꿔 쓴다. 멈추면 안전 정지
REG_MACHINE_STATE = 15  # 운전 상태 (MACHINE_*), 읽기 전용. 화면이 "운전 중/정지/비상정지"를 추측하지 않도록
CONTROL_REGISTER_COUNT = 6
TOTAL_REGISTER_COUNT = REGISTER_COUNT + CONTROL_REGISTER_COUNT
WRITABLE_REGISTERS = (REG_COMMAND, REG_SPEED, REG_MODE, REG_HEARTBEAT)

MACHINE_RUNNING, MACHINE_STOPPED, MACHINE_ESTOP = range(3)

CMD_NONE, CMD_START, CMD_STOP, CMD_ESTOP, CMD_RESET = range(5)
MODE_AUTO, MODE_MANUAL = 0, 1

# 거절 사유 (REG_REJECT 값)
REJECT_NONE = 0
REJECT_ESTOP = 1          # 비상정지 상태라 시작 불가 (리셋 먼저)
REJECT_FAULT = 2          # 과열 이상이라 시작 불가
REJECT_MANUAL = 3         # 수동 모드라 시작 불가
REJECT_SPEED_STEP = 4     # 속도를 한 번에 너무 많이 바꾸려 함
REJECT_HEARTBEAT = 5      # 하트비트가 끊겨 안전 정지됨 / 끊긴 상태라 시작 불가
REJECT_NOT_ESTOP = 6      # 비상정지 상태가 아닌데 리셋
REJECT_RANGE = 7          # 값이 허용 범위 밖

# Modbus 예외 코드
EXC_ILLEGAL_ADDRESS = 0x02   # 읽기 전용이거나 없는 주소
EXC_ILLEGAL_VALUE = 0x03     # 값이 범위 밖
EXC_DEVICE_FAILURE = 0x04    # 값은 맞지만 지금 상태에서는 안 됨 (인터록)

MAX_SPEED = 800
MAX_SPEED_STEP = 300         # 한 번에 바꿀 수 있는 속도 변화량
HEARTBEAT_TIMEOUT = 3.0      # 초. 첫 하트비트를 받은 뒤부터 감시한다

PHASE_IDLE, PHASE_APPROACH, PHASE_GRAB, PHASE_MOVE, PHASE_RELEASE, PHASE_RETURN = range(6)
PHASE_NAMES = ["대기", "접근", "집기", "이동", "놓기", "복귀"]

STATUS_NORMAL, STATUS_WARNING, STATUS_FAULT = range(3)

# ---- 동작 설정 --------------------------------------------------------------
POSES = {                      # (관절1, 관절2) 도 단위
    "home": (90.0, 20.0),
    "pick": (130.0, 60.0),
    "place": (50.0, 70.0),
}
# 단계별 (걸리는 시간 초, 목표 자세)
PHASE_PLAN = {
    PHASE_APPROACH: (1.5, "pick"),
    PHASE_GRAB: (0.8, "pick"),
    PHASE_MOVE: (2.0, "place"),
    PHASE_RELEASE: (0.8, "place"),
    PHASE_RETURN: (1.5, "home"),
}
NEXT_PHASE = {
    PHASE_APPROACH: PHASE_GRAB,
    PHASE_GRAB: PHASE_MOVE,
    PHASE_MOVE: PHASE_RELEASE,
    PHASE_RELEASE: PHASE_RETURN,
    PHASE_RETURN: PHASE_IDLE,
}

SENSOR_PULSE = 0.6        # 상자 감지 신호가 켜져 있는 시간(초)
AMBIENT_TEMP = 35.0       # 이보다 더 식지 않는다
START_TEMP = 40.0
WARN_TEMP = 65.0
FAULT_TEMP = 80.0
RECOVER_TEMP = 70.0       # 이상 상태는 이 온도 이하로 식어야 풀린다
CONVEYOR_SPEED = 500


def _smoothstep(t: float) -> float:
    return t * t * (3.0 - 2.0 * t)


class RobotSim:
    def __init__(
        self,
        name: str,
        seed: int | None = None,
        heat_rate: float = 0.15,      # 움직이는 동안 초당 오르는 온도
        cool_rate: float = 0.2,       # 쉬는 동안 초당 내리는 온도
        box_interval: tuple[float, float] = (5.0, 11.0),  # 다음 상자가 올 때까지(초). 사이클(6.6초)보다 길어야 로봇이 쉬는 시간이 생긴다
    ) -> None:
        self.name = name
        self.rng = random.Random(seed)
        self.heat_rate = heat_rate
        self.cool_rate = cool_rate
        self.box_interval = box_interval

        self.sim_time = 0.0
        self.phase = PHASE_IDLE
        self.phase_t = 0.0
        self.j1, self.j2 = POSES["home"]
        self._pose_from = (self.j1, self.j2)
        self._pose_to = (self.j1, self.j2)
        self.gripper = 0
        self.count = 0
        self.temp = START_TEMP
        self.status = STATUS_NORMAL
        self._fault_latched = False
        self.last_cycle = 0.0
        self._cycle_start = 0.0

        self.box_waiting = False
        self._box_timer = self.rng.uniform(*box_interval)
        self._sensor_left = 0.0

        # 제어 상태 (처음에는 지금까지처럼 자동으로 돌아간다)
        self.running = True            # 새 사이클을 시작해도 되는가 (정지 명령이면 False)
        self.estopped = False          # 비상정지 래치. 리셋 명령 전까지 유지
        self.speed = CONVEYOR_SPEED
        self.mode = MODE_AUTO
        self.reject_reason = REJECT_NONE
        self._hb_value = 0
        self._hb_armed = False         # 첫 하트비트를 받기 전에는 감시하지 않는다 (수집기만 쓸 때 영향 없음)
        self._hb_last = 0.0
        self.heartbeat_lost = False

    # ------------------------------------------------------------------
    def step(self, dt: float) -> None:
        """시간을 dt초 흘려 보낸다."""
        self.sim_time += dt
        self._update_box(dt)
        self._update_temperature(dt)
        self._update_status()
        self._check_heartbeat()
        if self.status == STATUS_FAULT or self.estopped:
            self._stop_in_place()
            return
        self._update_motion(dt)

    def registers(self) -> list[int]:
        return [
            int(round(self.j1 * 10)),
            int(round(self.j2 * 10)),
            self.gripper,
            self.phase,
            1 if self._sensor_left > 0 else 0,
            self.count & 0xFFFF,
            int(round(self.temp * 10)),
            self.status,
            int(round(self.last_cycle * 10)),
            0 if (self.status == STATUS_FAULT or self.estopped) else self.speed,
        ]

    @property
    def machine_state(self) -> int:
        """운전 상태: 비상정지가 가장 우선, 다음이 운전 중, 나머지는 정지 (정지 명령·수동 모드·하트비트 끊김 포함)."""
        if self.estopped:
            return MACHINE_ESTOP
        if self.running and self.mode == MODE_AUTO:
            return MACHINE_RUNNING
        return MACHINE_STOPPED

    def all_registers(self) -> list[int]:
        """감시용 10개 + 제어용 6개 (주소 0~15)."""
        return self.registers() + [
            CMD_NONE,                      # 명령은 바로 처리되므로 항상 0
            self.speed,
            self.mode,
            self.reject_reason,
            self._hb_value,
            self.machine_state,
        ]

    # ---- 쓰기 -------------------------------------------------------------
    def check_write(self, addr: int, value: int) -> int:
        """상태를 바꾸지 않고 주소·값 모양만 검사한다. 0이면 통과, 아니면 Modbus 예외 코드."""
        if addr not in WRITABLE_REGISTERS:
            return EXC_ILLEGAL_ADDRESS
        if not 0 <= value <= 0xFFFF:
            return EXC_ILLEGAL_VALUE
        if addr == REG_COMMAND and value > CMD_RESET:
            return EXC_ILLEGAL_VALUE
        if addr == REG_SPEED and value > MAX_SPEED:
            return EXC_ILLEGAL_VALUE
        if addr == REG_MODE and value not in (MODE_AUTO, MODE_MANUAL):
            return EXC_ILLEGAL_VALUE
        return 0

    def write_register(self, addr: int, value: int) -> int:
        """레지스터 하나를 쓴다. 0이면 받아들임, 아니면 Modbus 예외 코드 (거절 이유는 REG_REJECT에 남는다)."""
        exc = self.check_write(addr, value)
        if exc:
            if exc == EXC_ILLEGAL_VALUE and addr != REG_HEARTBEAT:
                self.reject_reason = REJECT_RANGE
            return exc
        if addr == REG_HEARTBEAT:
            return self._write_heartbeat(value)
        if addr == REG_COMMAND:
            return self._write_command(value)
        if addr == REG_SPEED:
            if abs(value - self.speed) > MAX_SPEED_STEP:
                return self._refuse(REJECT_SPEED_STEP)
            self.speed = value
        else:  # REG_MODE
            self.mode = value
            if value == MODE_MANUAL:
                self.running = False        # 수동으로 바꾸면 자동 사이클은 서고, 다시 자동+시작해야 돈다
        self.reject_reason = REJECT_NONE
        return 0

    def _refuse(self, reason: int) -> int:
        self.reject_reason = reason
        return EXC_DEVICE_FAILURE

    def _write_command(self, cmd: int) -> int:
        if cmd == CMD_NONE:
            return 0
        if cmd == CMD_ESTOP:                 # 비상정지는 어떤 상태에서도 받아들인다
            self.estopped = True
            self.running = False
            self._stop_in_place()
        elif cmd == CMD_STOP:                # 정지: 하던 사이클은 마치고 새 사이클은 시작하지 않는다
            self.running = False
        elif cmd == CMD_RESET:
            if not self.estopped:
                return self._refuse(REJECT_NOT_ESTOP)
            self.estopped = False            # 리셋만으로는 다시 돌지 않는다. 시작 명령이 따로 필요
        else:  # CMD_START
            if self.estopped:
                return self._refuse(REJECT_ESTOP)
            if self.status == STATUS_FAULT:
                return self._refuse(REJECT_FAULT)
            if self.heartbeat_lost:
                return self._refuse(REJECT_HEARTBEAT)
            if self.mode == MODE_MANUAL:
                return self._refuse(REJECT_MANUAL)
            self.running = True
        self.reject_reason = REJECT_NONE
        return 0

    def _write_heartbeat(self, value: int) -> int:
        # 값이 바뀌어야 살아 있다고 본다 (같은 값을 반복해서 보내는 멈춘 HMI를 걸러낸다).
        # 거절 사유는 건드리지 않는다: 주기적으로 오는 하트비트가 직전 거절 사유를 지우면 안 된다.
        if not self._hb_armed or value != self._hb_value:
            self._hb_last = self.sim_time
            self.heartbeat_lost = False
        self._hb_armed = True
        self._hb_value = value
        return 0

    def _check_heartbeat(self) -> None:
        if self._hb_armed and not self.heartbeat_lost and self.sim_time - self._hb_last > HEARTBEAT_TIMEOUT:
            self.heartbeat_lost = True
            self.running = False
            self.reject_reason = REJECT_HEARTBEAT
            self._stop_in_place()

    # ------------------------------------------------------------------
    def _update_box(self, dt: float) -> None:
        if not self.box_waiting and not self.estopped:
            self._box_timer -= dt * self.speed / CONVEYOR_SPEED     # 컨베이어가 빠르면 상자가 더 자주 온다
            if self._box_timer <= 0:
                self.box_waiting = True
                self._sensor_left = SENSOR_PULSE
        if self._sensor_left > 0:
            self._sensor_left = max(0.0, self._sensor_left - dt)

    def _update_temperature(self, dt: float) -> None:
        active = self.phase != PHASE_IDLE
        rate = self.heat_rate if active else -self.cool_rate
        self.temp += rate * dt + self.rng.uniform(-0.02, 0.02)
        self.temp = max(AMBIENT_TEMP, self.temp)

    def _update_status(self) -> None:
        if self.temp >= FAULT_TEMP:
            self._fault_latched = True
        elif self.temp <= RECOVER_TEMP:
            self._fault_latched = False

        if self._fault_latched:
            self.status = STATUS_FAULT
        elif self.temp >= WARN_TEMP:
            self.status = STATUS_WARNING
        else:
            self.status = STATUS_NORMAL

    def _stop_in_place(self) -> None:
        """이상이 되면 그 자리에서 멈춘다. 복구 후 현재 자세에서 다시 시작한다."""
        self.phase = PHASE_IDLE
        self.phase_t = 0.0

    def _update_motion(self, dt: float) -> None:
        if self.phase == PHASE_IDLE:
            if self.box_waiting and self.running and self.mode == MODE_AUTO:
                self._cycle_start = self.sim_time
                self._enter(PHASE_APPROACH)
            return

        duration = PHASE_PLAN[self.phase][0]
        self.phase_t += dt
        t = min(self.phase_t / duration, 1.0)
        s = _smoothstep(t)
        self.j1 = self._pose_from[0] + (self._pose_to[0] - self._pose_from[0]) * s
        self.j2 = self._pose_from[1] + (self._pose_to[1] - self._pose_from[1]) * s
        if self.phase_t >= duration:
            self._advance()

    def _enter(self, phase: int) -> None:
        self.phase = phase
        self.phase_t = 0.0
        self._pose_from = (self.j1, self.j2)
        self._pose_to = POSES[PHASE_PLAN[phase][1]]
        if phase == PHASE_GRAB:
            self.gripper = 1
            self.box_waiting = False      # 상자를 집었으니 다음 상자를 기다린다
            self._box_timer = self.rng.uniform(*self.box_interval)
        elif phase == PHASE_RELEASE:
            self.gripper = 0

    def _advance(self) -> None:
        finished = self.phase
        if finished == PHASE_RELEASE:
            self.count = (self.count + 1) & 0xFFFF
        nxt = NEXT_PHASE[finished]
        if nxt == PHASE_IDLE:
            self.phase = PHASE_IDLE
            self.phase_t = 0.0
            self.last_cycle = self.sim_time - self._cycle_start
        else:
            self._enter(nxt)
