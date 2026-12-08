# 服务器路由清单（自动生成）

> 由 `installer/server/tools/list_routes.py` 生成。
> `*` 表示 `startswith` 前缀匹配。行号为生成时源码行号。

## 一、入口分发（http_server.py 的 if/elif）

### do_GET（5 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `.startswith(` | `/api/*` | http_server.py:489 |
| `.startswith(` | `/recordings/*` | http_server.py:514 |
| `==` | `/update/latest` | http_server.py:521 |
| `.startswith(` | `/update/file/*` | http_server.py:525 |
| `.startswith(` | `/admin/*` | http_server.py:555 |

### do_POST（4 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `.startswith(` | `/api/*` | http_server.py:570 |
| `.startswith(` | `/admin/*` | http_server.py:600 |
| `.startswith(` | `/install/*` | http_server.py:600 |
| `.startswith(` | `/account/*` | http_server.py:600 |

小计：9 条路由条件。

## 二、旧分支（features/*.py 的 if/elif）

### features/admin.py（92 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `==` | `/admin/marking/config` | features/admin.py:116 |
| `.startswith(` | `/admin/auth/*` | features/admin.py:122 |
| `.startswith(` | `/admin/org/*` | features/admin.py:122 |
| `.startswith(` | `/admin/code/*` | features/admin.py:122 |
| `.startswith(` | `/admin/user/*` | features/admin.py:122 |
| `.startswith(` | `/admin/parent/*` | features/admin.py:122 |
| `.startswith(` | `/admin/feature/*` | features/admin.py:122 |
| `.startswith(` | `/admin/score/*` | features/admin.py:122 |
| `.startswith(` | `/admin/roster/*` | features/admin.py:122 |
| `.startswith(` | `/admin/stats*` | features/admin.py:122 |
| `.startswith(` | `/admin/login/list*` | features/admin.py:122 |
| `==` | `/admin/auth/info` | features/admin.py:126 |
| `==` | `/admin/score/roles` | features/admin.py:130 |
| `==` | `/admin/score/class_teachers` | features/admin.py:134 |
| `==` | `/admin/roster/list` | features/admin.py:138 |
| `==` | `/admin/parent/list` | features/admin.py:142 |
| `==` | `/admin/org/list` | features/admin.py:151 |
| `==` | `/admin/code/list` | features/admin.py:155 |
| `==` | `/admin/code/export` | features/admin.py:170 |
| `==` | `/admin/code/export.csv` | features/admin.py:182 |
| `==` | `/admin/user/list` | features/admin.py:206 |
| `==` | `/admin/user/login_logs` | features/admin.py:222 |
| `==` | `/admin/login/list` | features/admin.py:229 |
| `==` | `/admin/feature/list` | features/admin.py:243 |
| `==` | `/admin/stats` | features/admin.py:247 |
| `==` | `/admin/live/list` | features/admin.py:251 |
| `==` | `/admin/im/isa_live/find` | features/admin.py:258 |
| `==` | `/admin/im/room/stats` | features/admin.py:267 |
| `==` | `/admin/im/room/messages` | features/admin.py:275 |
| `==` | `/admin/install/get` | features/admin.py:285 |
| `==` | `/admin/install/list` | features/admin.py:294 |
| `==` | `/admin/im/stats` | features/admin.py:303 |
| `==` | `/admin/im/online` | features/admin.py:310 |
| `==` | `/admin/im/rooms` | features/admin.py:319 |
| `==` | `/admin/im/members` | features/admin.py:335 |
| `==` | `/admin/member/list` | features/admin.py:343 |
| `==` | `/admin/audit/list` | features/admin.py:354 |
| `.startswith(` | `/admin/auth/*` | features/admin.py:372 |
| `.startswith(` | `/admin/org/*` | features/admin.py:372 |
| `.startswith(` | `/admin/code/*` | features/admin.py:372 |
| `.startswith(` | `/admin/user/*` | features/admin.py:372 |
| `.startswith(` | `/admin/feature/*` | features/admin.py:372 |
| `.startswith(` | `/admin/score/*` | features/admin.py:372 |
| `.startswith(` | `/admin/roster/*` | features/admin.py:372 |
| `.startswith(` | `/admin/marking/*` | features/admin.py:372 |
| `==` | `/admin/roster/class/save` | features/admin.py:377 |
| `==` | `/admin/score/roles/grant` | features/admin.py:381 |
| `==` | `/admin/score/class_teachers/set` | features/admin.py:385 |
| `==` | `/admin/marking/config` | features/admin.py:389 |
| `==` | `/admin/auth/login` | features/admin.py:393 |
| `==` | `/admin/auth/logout` | features/admin.py:403 |
| `==` | `/admin/auth/change_password` | features/admin.py:407 |
| `in` | `/admin/auth/create` | features/admin.py:424 |
| `in` | `/admin/auth/bootstrap` | features/admin.py:424 |
| `==` | `/admin/org/create` | features/admin.py:428 |
| `==` | `/admin/org/update` | features/admin.py:432 |
| `==` | `/admin/code/generate` | features/admin.py:436 |
| `==` | `/admin/code/disable` | features/admin.py:452 |
| `==` | `/admin/user/reset_password` | features/admin.py:456 |
| `==` | `/admin/user/reset_code` | features/admin.py:460 |
| `==` | `/admin/user/batch_reset_password` | features/admin.py:464 |
| `==` | `/admin/user/disable` | features/admin.py:480 |
| `==` | `/admin/user/set_name` | features/admin.py:484 |
| `==` | `/admin/user/set_teaching` | features/admin.py:488 |
| `==` | `/admin/user/set_license` | features/admin.py:495 |
| `==` | `/admin/feature/grant` | features/admin.py:509 |
| `==` | `/account/register` | features/admin.py:513 |
| `==` | `/account/login` | features/admin.py:517 |
| `==` | `/install/register` | features/admin.py:531 |
| `==` | `/install/ping` | features/admin.py:557 |
| `==` | `/admin/install/bind` | features/admin.py:565 |
| `==` | `/admin/live/stop` | features/admin.py:575 |
| `==` | `/admin/im/isa_live/clear` | features/admin.py:582 |
| `==` | `/admin/im/room/clear_messages` | features/admin.py:597 |
| `==` | `/admin/im/room/delete_message` | features/admin.py:613 |
| `==` | `/admin/im/room/retract_message` | features/admin.py:628 |
| `==` | `/admin/im/room/delete_range` | features/admin.py:643 |
| `==` | `/admin/im/room/purge_text` | features/admin.py:660 |
| `==` | `/admin/install/delete` | features/admin.py:676 |
| `==` | `/admin/meta/set_next_user_no` | features/admin.py:685 |
| `==` | `/admin/update/set_latest` | features/admin.py:692 |
| `==` | `/admin/im/set_level` | features/admin.py:699 |
| `==` | `/admin/im/revoke_tokens` | features/admin.py:715 |
| `==` | `/admin/member/update` | features/admin.py:730 |
| `==` | `/admin/im/room/remove_member` | features/admin.py:738 |
| `==` | `/admin/im/room/add_member` | features/admin.py:745 |
| `==` | `/admin/im/room/prune` | features/admin.py:755 |
| `==` | `/admin/im/rooms/create` | features/admin.py:774 |
| `==` | `/admin/im/rooms/update` | features/admin.py:782 |
| `==` | `/admin/im/rooms/delete` | features/admin.py:790 |
| `==` | `/admin/user/update` | features/admin.py:798 |
| `==` | `/admin/user/renumber` | features/admin.py:817 |

### features/auth.py（13 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `in` | `/auth/info` | features/auth.py:656 |
| `in` | `/user/info` | features/auth.py:656 |
| `==` | `/user/permissions` | features/auth.py:665 |
| `==` | `/auth/devices` | features/auth.py:669 |
| `==` | `/auth/activate` | features/auth.py:680 |
| `==` | `/auth/login` | features/auth.py:696 |
| `==` | `/auth/profile` | features/auth.py:710 |
| `==` | `/auth/logout` | features/auth.py:718 |
| `==` | `/auth/devices/revoke` | features/auth.py:723 |
| `==` | `/auth/devices/label` | features/auth.py:731 |
| `==` | `/auth/change_password` | features/auth.py:739 |
| `==` | `/auth/reset_by_code` | features/auth.py:753 |
| `==` | `/license/renew` | features/auth.py:766 |

### features/im.py（37 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `==` | `/im/rooms` | features/im.py:3530 |
| `==` | `/im/rooms_heads` | features/im.py:3535 |
| `==` | `/im/profile` | features/im.py:3540 |
| `in` | `/im/messages` | features/im.py:3545 |
| `in` | `/im_poll_messages` | features/im.py:3545 |
| `==` | `/im/longpoll` | features/im.py:3554 |
| `in` | `/im/messages` | features/im.py:3569 |
| `in` | `/im_poll_messages` | features/im.py:3569 |
| `==` | `/im/auth/handshake` | features/im.py:3578 |
| `==` | `/im/auth/logout` | features/im.py:3586 |
| `==` | `/im/send` | features/im.py:3591 |
| `in` | `/im/retract_message` | features/im.py:3599 |
| `in` | `/im/retract` | features/im.py:3599 |
| `==` | `/im/room/create` | features/im.py:3607 |
| `==` | `/im/room/join` | features/im.py:3612 |
| `==` | `/im/room/dissolve` | features/im.py:3617 |
| `==` | `/im/room/members` | features/im.py:3622 |
| `==` | `/im/room/invite` | features/im.py:3627 |
| `==` | `/im/search` | features/im.py:3632 |
| `==` | `/im/set_remark` | features/im.py:3637 |
| `in` | `/im/dm/open` | features/im.py:3642 |
| `in` | `/im_open_dm` | features/im.py:3642 |
| `==` | `/im/profile` | features/im.py:3655 |
| `==` | `/im/pledge/accept` | features/im.py:3660 |
| `==` | `/im/presence/beat` | features/im.py:3665 |
| `in` | `/friend/request` | features/im.py:3670 |
| `in` | `/friend_request` | features/im.py:3670 |
| `in` | `/friend/accept` | features/im.py:3675 |
| `in` | `/friend_accept` | features/im.py:3675 |
| `in` | `/friend/deny` | features/im.py:3680 |
| `in` | `/friend_deny` | features/im.py:3680 |
| `in` | `/friend/list` | features/im.py:3685 |
| `in` | `/friend_list` | features/im.py:3685 |
| `in` | `/friend/remove` | features/im.py:3690 |
| `in` | `/friend_remove` | features/im.py:3690 |
| `==` | `/group/kick` | features/im.py:3695 |
| `==` | `/group/mute` | features/im.py:3700 |

### features/parent.py（4 条）

| 匹配 | 路径 | 位置 |
| --- | --- | --- |
| `==` | `/parent/register` | features/parent.py:179 |
| `==` | `/parent/bind` | features/parent.py:191 |
| `==` | `/parent/invite` | features/parent.py:201 |
| `==` | `/parent/remove` | features/parent.py:211 |

小计：146 条路由条件。

## 三、注册表（@route 装饰器）

| 方法 | 路径 | 位置 |
| --- | --- | --- |
| `GET` | `/health` | `http_server.py:44` |
| `GET` | `/version` | `http_server.py:69` |
| `POST` | `/nova/board/images/put` | `features/board_images.py:59` |
| `POST` | `/nova/board/images/delete` | `features/board_images.py:136` |
| `GET` | `/nova/board/images` | `features/board_images.py:174` |
| `GET` | `/nova/board/images/raw` | `features/board_images.py:199` |
| `POST` | `/nova/board/questions/put` | `features/board_questions.py:38` |
| `GET` | `/nova/board/questions` | `features/board_questions.py:84` |
| `POST` | `/nova/board/questions/delete` | `features/board_questions.py:108` |
| `GET` | `/cloud/backup` | `features/cloud.py:75` |
| `POST` | `/cloud/backup` | `features/cloud.py:80` |
| `POST` | `/client/log` | `features/diag.py:47` |
| `GET` | `/nova/exam/archive/image` | `features/exam_archive.py:372` |
| `POST` | `/nova/exam/archive/upload` | `features/exam_archive.py:377` |
| `GET` | `/nova/exam/archive/list` | `features/exam_archive.py:387` |
| `GET` | `/nova/exam/share/list` | `features/exam_share.py:525` |
| `GET` | `/nova/exam/share/get` | `features/exam_share.py:535` |
| `POST` | `/nova/exam/share/create` | `features/exam_share.py:542` |
| `POST` | `/nova/exam/share/update` | `features/exam_share.py:549` |
| `POST` | `/nova/exam/share/join` | `features/exam_share.py:556` |
| `POST` | `/nova/exam/share/revoke` | `features/exam_share.py:563` |
| `GET` | `/nova/files/list` | `features/files.py:266` |
| `POST` | `/nova/files/put` | `features/files.py:311` |
| `POST` | `/nova/files/move` | `features/files.py:466` |
| `POST` | `/nova/files/delete` | `features/files.py:518` |
| `GET` | `/nova/files/get` | `features/files.py:589` |
| `POST` | `/nova/files/meta` | `features/files.py:613` |
| `GET` | `/nova/files/raw` | `features/files.py:647` |
| `POST` | `/nova/files/share` | `features/files.py:845` |
| `POST` | `/nova/files/share/revoke` | `features/files.py:956` |
| `POST` | `/nova/files/share/revoke_batch` | `features/files.py:1008` |
| `POST` | `/nova/files/share/manage` | `features/files.py:1065` |
| `GET` | `/nova/files/shared` | `features/files.py:1115` |
| `GET` | `/nova/files/shared/raw` | `features/files.py:1186` |
| `POST` | `/nova/files/shared/save` | `features/files.py:1264` |
| `GET` | `/nova/llm/profile` | `features/llm_profile.py:141` |
| `POST` | `/nova/llm/profile` | `features/llm_profile.py:146` |
| `POST` | `/marking/v1/chat/completions` | `features/marking.py:94` |
| `POST` | `/marking/chat/completions` | `features/marking.py:94` |
| `POST` | `/nova/observations` | `features/observations.py:173` |
| `GET` | `/nova/observations/summary` | `features/observations.py:180` |
| `GET` | `/auth/qr/poll` | `features/qr_login.py:207` |
| `POST` | `/auth/qr/create` | `features/qr_login.py:217` |
| `POST` | `/auth/qr/confirm` | `features/qr_login.py:226` |
| `GET` | `/recordings/mkdir` | `features/recordings.py:170` |
| `GET` | `/recordings/move` | `features/recordings.py:175` |
| `GET` | `/recordings/delete` | `features/recordings.py:180` |
| `POST` | `/recordings/mkdir` | `features/recordings.py:197` |
| `POST` | `/recordings/move` | `features/recordings.py:218` |
| `POST` | `/recordings/delete` | `features/recordings.py:227` |
| `GET` | `/recordings/list` | `features/recordings.py:257` |
| `GET` | `/recordings/upload_progress` | `features/recordings.py:332` |
| `POST` | `/recordings/upload` | `features/recordings.py:417` |
| `POST` | `/recordings/upload_chunk` | `features/recordings.py:475` |
| `GET` | `/nova/roster/classes` | `features/rosters.py:152` |
| `POST` | `/nova/roster/classes` | `features/rosters.py:157` |
| `GET` | `/nova/roster/class` | `features/rosters.py:1203` |
| `POST` | `/nova/roster/class/save` | `features/rosters.py:1212` |
| `GET` | `/nova/roster/mine` | `features/rosters.py:1222` |
| `POST` | `/nova/roster/mine/codes` | `features/rosters.py:1230` |
| `GET` | `/nova/scores/list` | `features/scores.py:3479` |
| `GET` | `/nova/scores/scope` | `features/scores.py:3488` |
| `GET` | `/nova/scores/overview` | `features/scores.py:3493` |
| `GET` | `/nova/org/roles` | `features/scores.py:3501` |
| `POST` | `/nova/org/roles/grant` | `features/scores.py:3506` |
| `GET` | `/nova/org/class_teachers` | `features/scores.py:3513` |
| `POST` | `/nova/org/class_teachers/set` | `features/scores.py:3520` |
| `GET` | `/nova/scores/bindings` | `features/scores.py:3654` |
| `GET` | `/nova/scores/parent_overview` | `features/scores.py:3661` |
| `GET` | `/nova/scores/exam_detail` | `features/scores.py:3668` |
| `GET` | `/nova/scores/groups` | `features/scores.py:3676` |
| `GET` | `/nova/scores/groups/table` | `features/scores.py:3681` |
| `POST` | `/nova/scores/groups/create` | `features/scores.py:3689` |
| `POST` | `/nova/scores/groups/join` | `features/scores.py:3696` |
| `POST` | `/nova/scores/groups/leave` | `features/scores.py:3703` |
| `POST` | `/nova/scores/groups/delete` | `features/scores.py:3710` |
| `GET` | `/nova/scores/history` | `features/scores.py:3717` |
| `GET` | `/parent/me` | `features/scores.py:3724` |
| `GET` | `/parent/children` | `features/scores.py:3729` |
| `GET` | `/parent/report` | `features/scores.py:3734` |
| `GET` | `/parent/family` | `features/scores.py:3744` |
| `GET` | `/nova/scores/family` | `features/scores.py:3753` |
| `POST` | `/nova/scores/unbind` | `features/scores.py:3762` |
| `POST` | `/nova/scores/upload` | `features/scores.py:3774` |
| `POST` | `/nova/scores/bindcode` | `features/scores.py:3779` |
| `POST` | `/nova/scores/bindcodes` | `features/scores.py:3784` |
| `GET` | `/nova/update` | `features/update.py:190` |
| `GET` | `/nova/changelog` | `features/update.py:196` |
| `POST` | `/admin/nova/update/set_latest` | `features/update.py:216` |

合计：入口分发 9 条 + features 旧分支 146 条 + 注册表 89 条 = 244 条。
