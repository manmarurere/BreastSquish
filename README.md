# BreastSquish

**FF14 GPose 向けのリアルタイム胸軟体衝突・へこみプラグイン（Dalamud API 15 / 日本語・English 対応）**

大きな胸のモデルで脚を抱えたり腕を組んだり、2人ポーズで胸に触れたりしたときに起きる「太もも・腕・手への埋まり込み」を抑え、**当たっている部分だけを自然にへこませて周囲の肉を盛り上げる** Dalamud プラグインです。

[English summary below](#english-summary)

---

## 主な機能

- **日本語 / English UI 切替**
  - Dalamud の表示言語に合わせて初回から日本語または英語が自動で選ばれ、ウィンドウ右上の **`English` / `日本語`** ボタンでいつでもワンクリック切替できます（選択は自動保存）。
- **自分の体との自動衝突**
  - 太もも・脚、上腕・前腕、手（5本指）の形と姿勢をリアルタイムに読み取り、胸が触れている箇所だけを押し込みます。
- **他キャラの体との衝突（2人ポーズ・Brio 対応）**
  - 近く（半径 2m 以内）にいる別キャラの手・5本指・腕・脚にも自動反応します。部位ごとの ON/OFF が可能です。
- **全種族の骨格補正（`human.pbd`）対応**
  - ゲーム内の種族ボーン補正データ（`human.pbd`）を読み込み、基準ボディ（`c0201`）をベースにした裸・服モデルを他種族の骨格で着ているときの体型差を自動で補正します。
- **自然な質感表現**
  - へこんだ分の体積を周囲へ逃がす「肉の盛り上がり」、左右の胸がぶつかる「谷間の押し合い」、へこみ箇所の影とツヤを整える「法線再計算」を行います。
- **裸ボディ・服の両対応＆着替え自動検知**
  - 裸ボディだけでなく、肌＋ブラ＋上着など複数パーツに分かれた服モデルも一体の変位場でまとめて変形します。着替えを 0.5 秒ごとに検知して自動で再読み込みします。
- **GPose 出入りの自動追従 ＆ 同じモデルの 2 人並び分離（Brio クローン対応）**
  - GPose に入ると自動で `[GPose]` 側のキャラへ切り替わり、抜けると通常画面のキャラへ戻ります。
  - 2 人のキャラがまったく同じ裸モデルを着て並んで撮影しても、対象キャラの胸だけをへこませて相手側の胸が連動しないように分離します。
- **手動の押し当て玉（最大 2 個・3D 可視化付き）**
  - ポーズだけでは再現しにくい押し付けや微調整用に、3D ワイヤーフレームで位置を見ながら動かせる手動の玉を 2 個備えています（小窓を閉じると自動で非表示になります）。
- **直感的な UI と設定の自動保存**
  - ワンクリックの質感プリセット 4 種（「標準バランス」「やわらか」「くっきり」「ひかえめ」）と 3 タブ構成（かんたん調整／部位ごとの微調整／手動の玉）。調整した設定は自動で保存され、次回起動時も引き継がれます。

---

## 動作環境

- **FINAL FANTASY XIV（Dawntrail 7.x / DirectX 11 / Windows x64）**
- **XIVLauncher / Dalamud（API Level 15）**
- Penumbra・Brio・Customize+・Glamourer と併用可能（必須ではありませんが、高精細ボディ Mod や Brio と組み合わせた GPose 撮影を想定しています）

---

## 導入方法

### 方法 1：Dalamud カスタムプラグインリポジトリから導入（おすすめ）

1. ゲーム内で `/xlsettings` を開き、**「実験的機能（Experimental）」** タブの **カスタムプラグインリポジトリ** に以下の URL を追加して保存します。
   ```text
   https://raw.githubusercontent.com/manmarurere/BreastSquish/main/repo.json
   ```
2. `/xlplugins` を開き、**`BreastSquish`** を検索してインストールします。

### 方法 2：Releases から手動導入（Dev Plugin）

1. [Releases](../../releases/latest) から `latest.zip` をダウンロードし、任意のフォルダへ解凍します。
2. `/xlsettings` → **「開発ツール（Dev Tools）」**（またはプラグインインストーラー設定）で解凍先フォルダの `BreastSquish.dll` を指定して読み込みます。

### 方法 3：ソースコードからビルド

- [.NET 10 SDK](https://dotnet.microsoft.com/) と XIVLauncher（Dalamud API 15）が必要です。
  ```powershell
  dotnet build BreastSquish.csproj -c Release
  ```
- Dalamud の参照パスが異なる場合は `-p:DalamudLibPath="C:\path\to\Hooks\dev\"` を指定してください。

---

## 基本的な使い方

1. チャット欄に **`/bsquish`** と入力して設定ウィンドウを開きます（GPose 中も表示されます）。
2. 上部のプルダウンから対象キャラを選び、**`モデル読込`**（英語 UI では **`Load Model`**）を押します。
3. **`胸のへこみ変形を有効にする`** にチェックを入れると、即座にリアルタイム変形が始まります（チェックを外すと元の形に戻ります）。
4. 普段は **`かんたん調整`** タブのプリセットと 3 本のスライダー（へこみの強さ・柔らかさ・肉の盛り上がり）だけで調整できます。
   - 太もも・腕・手の当たり具合を個別に詰めたいときは **`部位ごとの微調整`** タブを使用します（各スライダー横の `[戻]` / `[Rst]` ボタンで初期値に戻せます）。
   - 手動で押し当てたいときは **`手動の玉（3D可視化）`** タブで玉 1 / 玉 2 を ON にして位置・半径を調整します。
5. スクリーンショット撮影時は **`/bsquish` ウィンドウを閉じる**（または「確認用の3D判定枠を表示する」を OFF にする）と、3D の枠や玉の表示が消えて撮影できます。

---

## 対応ボディ・対応服について

装備中の `.mdl`、現在の骨格（`hkaPose`）、およびゲーム内の種族ボーン補正（`human.pbd`）をその場で読み取る仕組みのため、胸ボーンのウェイトを持つ女性用ボディ・服全般で動作する設計です。

- **対応している胸ボーン名**
  - 標準胸ボーン：`j_mune_l` / `j_mune_r`（Bibo+ / TitanFirm / Gen3 / バニラ系 等）
  - IVCS 系胸ボーン：`iv_c_mune_l` / `iv_c_mune_r` / `iv_mune_l` / `iv_mune_r`（RueXB / Rue / YAB+ 等）
- **実機での動作確認状況**
  - 作者環境では **ミコッテ女性（`c0801`）＋ RueXB+ ボディおよび Rue / YAB 系の服** で動作を確認しています。
  - **Bibo+ / Gen3 / バニラ装備・他種族などでの実機検証は未確認**です（仕組み上は動作する見込みですが、環境により見え方が異なる場合があります）。

---

## 注意点・制限事項

導入・使用前に以下の点をご確認ください。

1. **自分の画面専用（クライアント側のみ）**
   - 描画直前の頂点データをローカルで書き換える仕組みのため、他のプレイヤーや同期プラグイン（Mare / PlayerSync 等）には反映されません。主に GPose での撮影用途を想定しています。
2. **胸ボーンのない服では動きません**
   - フラット胸・男性用ボディ向け・胸ボーンのウェイトが振られていない硬い鎧やコートなどでは `胴:胸0頂点` となり変形しません。
3. **変形対象は「胴（top）」スロットのみ**
   - 現在のバージョンでは、胸の変形対象は **胴スロット（slot 1）** のみです。ブラやトップスが首・手首・アクセサリ枠などの別スロットに配置されている服 Mod では、別スロット側の服は追従しません。
4. **ポリゴン数が少ないモデルでの見た目**
   - 高精細ボディ Mod に比べて、バニラ装備など頂点数の少ないモデルでは指跡や細い腕の食い込みが粗く見える場合があります。
5. **DirectX 11 描画フックに伴うリスク**
   - 本プラグインは FF14 の DirectX 11 描画呼び出しをフックして頂点バッファを差し替えます。
   - ゲーム本体の大型アップデートや Dalamud API 更新後に一時的に動作しなくなったり、まれに描画崩れ・クラッシュの原因になる可能性があります。異変が出た場合は「胸のへこみ変形を有効にする」を OFF にするか、プラグインを無効化してください。
6. **処理負荷**
   - ポーズが静止している間はハッシュ比較で再計算をスキップするため、ほぼ無負荷です。
   - Brio 等でポーズを連続ドラッグしている間や、アニメーション再生中は 1 フレームあたり 10〜30ms 程度の CPU 計算が走ります（モデル頂点数・周辺キャラ数により変動します）。
7. **サードパーティ製プラグインに関する注意**
   - 本プラグインは非公式のサードパーティ製 Dalamud プラグインです。利用はすべて自己責任でお願いします。ゲーム内チャットでの言及や配信・SNS 等での取り扱いにも十分ご注意ください。

---

## 更新履歴 / Changelog

- **v0.2.0**
  - 日本語 / English UI 切替を追加（Dalamud 言語の自動判定＋ヘッダ右上の 1 クリック切替・自動保存）。
  - ゲーム内 `human.pbd` による全種族の骨格補正を実装し、他種族での腕・手・胸の位置ズレを解消。
  - GPose 開始・終了時の対象キャラ自動切替を追加。
  - 腕の当たり判定を滑らかな連続 3D カプセル方式へ刷新し、乳輪付近の波打ち・谷間中央の尖り（シーム誤溶接）を修正。
- **v0.1.0**
  - 初回公開（裸＆服対応、自分の脚・腕・5本指、他キャラ2人ポーズ、2人同一モデル分離、手動玉 3D 可視化、プリセット＆自動保存）。

---

## 仕組みと透明性（How it works）

全ソースコードを本リポジトリに公開しています。

- **外部へのネットワーク通信は一切行いません。**
- ローカルで読み取るもの：
  - 対象キャラ・周辺キャラのゲーム内骨格姿勢（`hkaPose`）、種族ボーン補正（`human.pbd`）、装備中 `.mdl` パス（Penumbra IPC またはゲーム内データ経由でモデル頂点を読み取り）
  - DirectX 11 の頂点バッファおよびボーン行列バッファ（2 人分離の照合と変形後頂点の差し替え用）
- ローカルへ書き込むもの：
  - Dalamud 標準の設定ファイル（スライダー・チェック状態・UI 言語の自動保存のみ）

---

## ライセンス

[MIT License](LICENSE)

---

## English Summary

**BreastSquish** is a real-time soft-body breast collision & indentation Dalamud plugin (API 15, Dawntrail 7.x, DirectX 11) designed for FFXIV GPose / Brio screenshots.

### Highlights
- **English / Japanese UI toggle**: automatically matches Dalamud's UI language on first launch, with a 1-click `English` / `日本語` button in the top-right header (auto-saved).
- **Real-time collision** with your own thighs, arms, and hands (5 fingers), nearby other actors' hands/arms/legs (2-character poses), and up to 2 adjustable manual spheres with 3D wireframe guides.
- **All-race bone deformer (`human.pbd`) support**: reads FFXIV's racial bone deformer so `c0201`-based bodies and outfits align accurately on other races' skeletons.
- **Volume-preserving bulge, cleavage push, and normal recalculation** for natural shadows and highlights.
- **Clothed & naked support**: deforms multi-submesh outfits (skin + bra + top) in a shared 3D displacement field with automatic outfit-change detection.
- **Auto GPose actor switching & same-model 2-actor isolation**: automatically switches to the GPose actor when entering GPose, and deforms only the selected actor even when two characters (including Brio clones) wear the exact same model.
- **Auto-saved settings**, 4 presets, and a 3-tab UI (opened via `/bsquish`).

### Install (Dalamud Custom Repository)
Add this URL in `/xlsettings` → **Experimental** → **Custom Plugin Repositories**:
```text
https://raw.githubusercontent.com/manmarurere/BreastSquish/main/repo.json
```
Then search for **BreastSquish** in `/xlplugins`.

### Supported Bodies & Caveats
- **Supported breast bones**: supports both standard (`j_mune_l` / `j_mune_r`) and IVCS-style (`iv_c_mune_l` / `iv_c_mune_r`) breast bones. *Note: live in-game testing has been performed on Miqo'te Female (`c0801`) with RueXB+ bodies and Rue/YAB outfits; Bibo+, Gen3, vanilla bodies, and other races are untested in-game.*
- **Client-side only**: visible only on your screen (not synced to other players).
- **Top slot only**: outfits without breast bone weights (`0` breast vertices) or bras placed on non-top equipment/accessory slots will not deform.
- **DirectX 11 hook**: uses runtime DX11 vertex buffer swapping; disable if a future game/Dalamud patch causes rendering issues. Use at your own risk.
- **Zero telemetry / no network access**: all source code is in this repository under the MIT License.
