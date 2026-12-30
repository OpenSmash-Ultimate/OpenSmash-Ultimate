"""Rollback netplay in the game's own Online mode (SSBU_RB_NET=online: runtime/hle_rb_core.c "the game's Online
mode", docs/MULTIPLAYER.md "Rollback in Online mode"): what ties it into the runtime, read from the sources.
Proven on the game headless (two games on one PC, Quickplay through the Online menu against a local lobby with the
NEX game server: both reach the fight, the final fight hashes of both games identical frame by frame, the results
and GSP reported, both back in Quickplay): see the PR and plan/JOURNAL.md. The link's part (an Online match's
numbers, the players the game's sockets talk to) is run for real by tests/test_rb_net.py (tools/dev/rbrelaytest.c).

- an Online match (melee mode 14, set up from the match set-up) is played with rollback when both games agree in
  time: the network player becomes a local one on the slot of its number; the game's own set-up comes back as the
  fight ends (its results, the GSP and the next search run as without rollback); otherwise the game's own netcode;
- the guest threads that wait in the sockets' poll park there during a savestate's hold (NEX's thread: a hold
  that waited for its poll took ~95 ms a save);
- a load puts back what the game's sockets took since its save (datagrams, NEX's stream bytes) and leaves out what
  the game sends again on a stream (the NEX connection and Pia's session survive rollbacks);
- a lost player or a desync writes the log's last [rb] lines to reports\\rollback_<time>.txt."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parent.parent


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


class OnlineMatch(unittest.TestCase):
    def test_switch(self):
        core = src('hle_rb_core.c')
        self.assertIn('net_online = e && !strncmp(e, "online", 6)', core)
        self.assertIn('ok = rbl_open_relay(RBL_ONLINE, net_n);', core, 'the link opens with no number')
        self.assertIn('if (net_online) net_armed = net_armed && online_setup(st);', core, 'only an agreed Online match is armed')

    def test_no_controls_left_from_the_last_fight(self):
        core = src('hle_rb_core.c')
        start = core.index('rbn_reset(net_mode == 2 ? net_n : 2')
        self.assertIn('net_live_pad = (RbnPad){0};', core[start:core.index('rbn_local(key, net_live == 1', start)],
                      'a fight\'s first local pad starts empty, not as the last fight ended')

    def test_setup(self):
        core = src('hle_rb_core.c')
        self.assertIn('#define ONLINE_MELEE 14', core)
        self.assertIn('#define ARENA_MELEE 20', core)
        self.assertIn('if (mode != ONLINE_MELEE && mode != ARENA_MELEE)', core,
                      'other matches (not Quickplay or a Battle Arena) are played alone or as a room match')
        self.assertIn('peers = net_recent_peers(seen, 8, 30000);', core, 'the other game: one of those Pia talks to')
        up = core[core.index('static int online_setup_try(u64 st) {'):]
        up = up[:up.index('\n}\n')]
        self.assertLess(up.index('online_places(st, &key, &people)'), up.index('if (may != RBM_OK) {'), 'how many play: the match says it (tests/test_rb_match.py), not the traffic')
        self.assertLess(up.index('if (may != RBM_OK) {'), up.index('online_take(own, seen[at])'))
        whole = core[core.index('static int online_setup(u64 st) {'):]
        whole = whole[:whole.index('\n}\n')]
        self.assertLess(whole.index('online_left.until = 0;'), whole.index('online_setup_try(st)'), 'a new match starts anew')
        self.assertIn('online_say(RBL_MATCH_LEFT);', whole, 'a match left to the game\'s own netcode: the other game is told')
        self.assertIn('int own = ld32(st + 0x78) == 0 && !ld8(st + 0x451) ? 0 : 1;', core, 'player 1 is the network player or this game')
        self.assertIn('if (waited >= ONLINE_WAIT_MS) {', core, 'a bounded wait for the other side')
        self.assertIn('if (heard > ONLINE_HEARD_MS || waited >= ONLINE_WAIT_MAX_MS) break;', core,
                      'longer only while the other game is heard, and never past ONLINE_WAIT_MAX_MS')
        self.assertIn('online_forget("no rollback on the other side");', core)
        # each panel: this game's own on its number's slot, the network player a local one
        self.assertIn('slot = type == 0 && !ld8(st + 0x451) ? (u32)net_local : (u32)idx;', core)
        self.assertIn('st32(st + 0x210, slot); st8(st + 0x451, 0);', core)
        self.assertIn('if (ch_have_mine && net_online) {', core, 'the game server\'s fighters and colours are kept')

    def test_game_setup_back(self):
        core = src('hle_rb_core.c')
        self.assertIn('f_71017880c0_orig(c);', core, 'the game\'s own record built again from its panel')
        self.assertIn('memcpy(online_rec[idx], P(u8, rec), ONLINE_REC); online_rec_have[idx] = 1;', core)
        # (the results page lost the loser's card and the names: the record's + 0xc, the fighter's number, stays the fight's)
        self.assertIn('rbm_record_back(G2W(rec, ONLINE_REC), online_rec[from], ONLINE_REC, keep); n++;', core)
        self.assertIn('int from = ring_on ? ring_at[p] : p;', core, 'each its own record, but for an arena pair moved to the first two')
        self.assertIn('if (ring_on) ring_results(rec, p, p < 2 ? p : -1);', core, 'the pair stays the first two for the results')
        self.assertIn('    if (!net_online) return;\n    ring_places_back();', core, 'and goes back to its arena places after them')
        self.assertIn('getenv("SSBU_RB_KEEP_FIGHTER"); keep = !(e && *e == \'0\');', core)
        restore = core[core.index('static void online_restore(void) {'):core.index('static void online_forget(')]
        self.assertNotIn('ONLINE_REC), online_rec[p], ONLINE_REC)', restore)
        self.assertNotIn('ONLINE_REC), online_rec[from], ONLINE_REC)', restore)
        self.assertIn('online_restore();   /* (an Online match: the game\'s own set-up back for its results) */', core)
        self.assertIn('if (all || (k != 9 && k != 0xa) || now == online_hdr_rb[k]) { st8(MELEE_INFO + k, online_hdr[k]); undone++; continue; }', core,
                      'the header put back but for a sudden death: + 9 and + 0xa kept (Wuhu Island crashed at the results with + 0xa back to 0)')
        self.assertIn('memcpy(online_hdr_rb, P(u8, MELEE_INFO), ONLINE_HDR); online_hdr_rb_have = 1;', core)
        # a Local Wireless room's match: its results on rollback's set-up, every player local (#180)
        self.assertIn('online_match = 1; online_lw = mode != ONLINE_MELEE && mode != ARENA_MELEE;', core,
                      'Quickplay and Battle Arena matches get the game set-up back; Local Wireless room matches do not')
        self.assertIn('if (online_lw) {', core)
        self.assertIn('else if (online_lw) st8(MELEE_INFO, LOCAL_MELEE);', core,
                      'a Local Wireless room fight is a local melee: the room mode split on C-stick inputs (#181)')
        self.assertIn('getenv("SSBU_RB_LW_RESTORE")', core)
        self.assertIn('if (net_online) { online_forget("the results are over"); net_armed = 0; }', core,
                      'the next match may have other players')

    def test_poll_parks(self):
        net, kernel = src('hle_net.c'), src('kernel.c')
        self.assertIn('if (c && kernel_rb_park_guest(NULL)) {', net)
        self.assertIn('kernel_rb_park_guest(c->thread);', net)
        self.assertIn('if (!kernel_rb_wake_hook) kernel_rb_wake_hook = net_wake;', net, 'a hold wakes the poll')
        self.assertIn('if (kernel_rb_wake_hook) kernel_rb_wake_hook();', kernel)
        self.assertIn('int kernel_rb_park_guest(void *kthread) {', kernel)

    def test_sockets_through_a_load(self):
        net, online, state = src('hle_net.c'), src('hle_online.c'), src('hle_rb_state.c')
        self.assertIn('s->net = net_rb_save();', state)
        self.assertIn('net_rb_load(s->net);', state)
        self.assertIn('free(s->net);', state)
        self.assertIn('if (rb_keep) keep_taken((int)(s - socks), s->port, d);', net, 'a datagram taken is kept')
        self.assertIn('d->next = s->head; s->head = d;', net, 'and put back in front at a load')
        self.assertIn('if (rb_keep) { hist_put(&st->hist, st->taken, st->buf, n); st->taken += n; }', online)
        self.assertIn('for (u64 k = 0; k < back; k++) st->buf[k] = st->hist[(o->s[i].taken + k) % HIST];', online)
        self.assertIn('if (st->shist && (u8)*p == st->shist[st->resend % HIST]) { p++; left--; st->resend++;', online,
                      'what is sent again is left out while it matches')

    def test_sockets_closed_or_made_since_a_save(self):
        net = src('hle_net.c')
        self.assertIn('if (s && rb_keep && s->type == SOCK_DGRAM_) { s->open = 2;', net, 'a socket closed is kept for a load')
        self.assertIn('if (socks[i].open == 2 && socks[i].closed_n > r->closed) {', net, 'and open again after one')
        self.assertIn('if (socks[i].open && socks[i].opened_n > r->opened && socks[i].type == SOCK_DGRAM_) {', net,
                      'one made since the save is gone again')
        self.assertIn('socks[fd - FD_BASE].open != 1) return NULL;', net, 'a kept one is closed for the game')

    def test_no_dialog_in_test_runs(self):
        core = src('hle_rb_core.c')
        self.assertIn('if ((off && off[0] == \'0\') || getenv("SSBU_SEQ") || (headless && headless[0] == \'1\')) return 0;', core)

    def test_online_delay(self):
        core = src('hle_rb_core.c')
        self.assertIn('net_delay = rbn_online_delay_for_rtt(worst);', core)   # (every mode, since 2026-11-24)
        self.assertNotIn('rbn_delay_for_rtt(worst)', core)
        # relay / host-join with no delay given measure it too (a fixed 2 waited every frame at 130 ms one way)
        self.assertRegex(core, r'int ok;\s+net_delay = -1;[^\n]*\n(?:\s+\*[^\n]*\n)*\s+if \(net_online\) \{')

    def test_report(self):
        core = src('hle_rb_core.c')
        self.assertIn('#define fprintf rb_fprintf', core, 'every [rb] line is kept')
        self.assertIn('reports\\\\rollback_%04d%02d%02d_%02d%02d%02d.txt', core)
        self.assertIn('rb_keep_dump(why_all);', core, 'a lost player')
        self.assertEqual(core.count('rb_keep_dump("a desync");'), 2, 'a desync')
        self.assertNotIn('click Collect logs', core, 'no such button in this port')

    def test_left_report_waits_for_the_box(self):
        # (a LEFT at a normal end - the other game's fight over a few frames first - writes no report; once this
        # fight goes on past their end the report comes with the box. SSBU_RB_LEFT_REPORT_NOW=1: at once, as 0.5.4)
        core = src('hle_rb_core.c')
        self.assertIn('else net_gone_mark(l.player, l.frame, NET_LEFT_WHY);', core)
        self.assertIn('if (why == NET_LEFT_WHY && !now_dump) { net_gone_dump_late[p] = 1; return; }', core)
        self.assertRegex(core, r'net_gone_shown\[p\] = 1;\s+if \(net_gone_dump_late\[p\]\) \{')
        self.assertIn('memset(net_gone_dump_late, 0, sizeof net_gone_dump_late);', core)
        self.assertIn('getenv("SSBU_RB_LEFT_REPORT_NOW")', core)

    def test_over_asked_after_the_other_games_end(self):
        # (the step moved to state 5/6 by the other game's end while rollback still plays here: left out to this
        # fight's end, then "over" asked as at state 4 - not the game's own "cut short, code 1". SSBU_RB_OVER_LATE=0)
        step = src('hle_online_delay.c')
        self.assertEqual(step.count('getenv("SSBU_RB_OVER_LATE")'), 2)
        self.assertIn('(st == 5 || st == 6) && !asked && !late_moved', step)
        self.assertIn('(ld8(self + 0x62) == 4 || (late_moved && self == late_self && late_held++ < LATE_HOLD))', step)
        self.assertRegex(step, r'\(st_now == 5 \|\| st_now == 6\) && \(\(late_moved && asked != 1\) \|\| moved_at_end\)\) \{[^}]*'
                               r'st8\(self \+ 0x63, 1\);\s+asked = 1;\s+penalty_settle\(c\);')

    def test_over_asked_when_moved_just_after_the_fight(self):
        # (the other game's end moved the step to 5/6 after this fight was over but before the step's next call: no end
        # asked, never seen moved during the fight - the same "over" and penalty_settle, under SSBU_RB_OVER_LATE)
        step = src('hle_online_delay.c')
        self.assertIn('int moved_at_end = !late_moved && asked == 0;', step)
        a = step.index('int moved_at_end')
        branch = step[step.rindex('} else if (played && rb_online_match_now() <= 0) {', 0, a):step.index('played = 0; late_moved = 0;', a)]
        self.assertIn('late_on && self == played_self', branch)
        self.assertIn('penalty_settle(c);', branch)
        self.assertIn('getenv("SSBU_RB_OVER_LATE")', branch)
        self.assertIn('played = 0; late_moved = 0;', step)

    def test_arena_end_as_the_scene_asks_it(self):
        # (a Battle Arena's match decided by rollback's fight: the scene's own end, main+0x16ce7c0(step, 1), over the
        # "over" written before; Quickplay, rooms and a match somebody left keep theirs. SSBU_RB_ARENA_END=0)
        step, core = src('hle_online_delay.c'), src('hle_rb_core.c')
        f = step[step.index('static void arena_scene_end('):step.index('static int rb_sd_end_let(')]
        self.assertIn('getenv("SSBU_RB_ARENA_END")', f)
        order = [f.index(x) for x in ('if (ld8(0x71052C51B0ull) != 20) return;', '!rb_online_arena_decided()', 'st8(self + 0x63, 0);',
                                      'keep_c = *c;', 'c->x[0] = self; c->x[1] = 1;', 'rt_call(c, SCENE_END);', '*c = keep_c;',
                                      'if (ld8(self + 0x63) != 2', 'st8(self + 0x63, 1);', 'rb_online_match_reported();')]
        self.assertEqual(order, sorted(order))
        self.assertIn('#define SCENE_END 0x71016ce7c0ull', step)
        self.assertEqual(len(re.findall(r'penalty_settle\(c\);\s+arena_scene_end\(c, self\);', step)), 2, 'both of its places')
        self.assertEqual(step.count('arena_scene_end(c, self);'), 2)
        d = core[core.index('static int arena_decided_now('):core.index('static void online_restore(void) {')]
        for x in ('online_lw', 'online_hdr[0] != ARENA_MELEE', 'net_n != 2', 'net_self_cut', 'net_gone_shown[p]', 'MS.end != MASTERY_END_LEFT'):
            self.assertIn(x, d)
        r = core[core.index('static void online_restore(void) {'):]
        self.assertLess(r.index('arena_decided_now()'), r.index('online_report_match();'), 'read before the report takes it')
        self.assertIn('online_reported = 0; online_arena_decided = 0;', core)

    def test_time_out_end(self):
        # (a time-out said "time", not "left" with nobody named - a report the lobby refused. SSBU_MASTERY_TIME_END=0)
        core = src('hle_rb_core.c')
        self.assertIn('getenv("SSBU_MASTERY_TIME_END")', core)
        self.assertIn('u32 slack = MS.limit / 16 > 600 ? MS.limit / 16 : 600;', core)
        self.assertIn('if (lf + slack >= MS.limit && (MS.stock_start == 0 || (read && alive >= 2))) timeout = 1;', core)

    def test_net_sim_on_the_relay_link(self):
        relay = src('hle_rb_relay.c')
        self.assertIn('getenv("SSBU_NET_SIM")', relay)
        self.assertIn('if (sim_loss > 0 && sim_rand() % 10000 < (unsigned)(sim_loss * 100))', relay)


class NexServer(unittest.TestCase):
    def test_close_reason_logged(self):
        import sys
        sys.path.insert(0, str(ROOT / 'tests'))
        import netproto   # (tools/nex is the lobby server's: skipped without a checkout of it)
        netproto.need_lobby()
        prudp = (netproto.SERVER_DIR / 'tools' / 'nex' / 'prudp.py').read_text(encoding='utf-8')
        server = (netproto.SERVER_DIR / 'tools' / 'nex' / 'server.py').read_text(encoding='utf-8')
        self.assertIn('c.why = why', prudp)
        self.assertIn('self.info(f"{self.name(conn)} left" + (f" ({why})" if why else ""))', server)


if __name__ == '__main__':
    unittest.main()
