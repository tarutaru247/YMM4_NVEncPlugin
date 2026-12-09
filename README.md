# NVENC プラグイン出力

YMM4(ゆっくりMovieMaker4)での動画書き出しを高速化するためのプラグインです。  
NVENC の非同期パイプラインエンコードに加え、v2.0 からは並列描画・静止フレームスキップを組み合わせた高速モードに対応しています。

## エンコード高速化
品質を損なわずにエンコードを高速化します。  
H.264 / H.265 (HEVC) / AV1 の全コーデックおよび NVEncC コマンドライン指定モードで高速モードを利用できます。

```
環境によるエンコード速度の違いや発生した問題などを報告していただけると大変助かります。
報告の際はPC環境(特にGPU)とエラーログ/デバッグログを教えてください。
```

## インストール
1. [リリースページ](https://github.com/tarutaru247/YMM4_NVEncPlugin/releases)もしくは[Booth](https://tarutaru247.booth.pm/)から、NVEncPlugin.ymmeをダウンロード
2. ダウンロードしたファイルを開くと、自動的にYMM4のプラグインインストーラーが起動します
3. インストーラーの指示に従いインストール

## アップデート
1. YMM4を終了します
2. 最新版の `NVEncPlugin.ymme` をダウンロードします
3. ダウンロードした `.ymme` ファイルを開き、YMM4のプラグインインストーラーで上書きインストールします
4. YMM4を起動し、出力形式に「NVENC プラグイン出力」が表示されることを確認します

うまく更新されない場合は、YMM4のプラグインフォルダから古い `NVEncVideoWriterPlugin` を削除してから、再度 `.ymme` を開いてインストールしてください。

## 使い方
1. YMM4の出力形式から「NVENC プラグイン出力」を選択
2. コーデック（H.264 / H.265 / AV1）、出力品質、ビットレート方式を設定
3. 必要に応じて「高速モード（並列描画）」関連のオプションを調整
4. H.265 の場合は「安定性重視（遅い）」で同期エンコードに切り替え可能（デフォルトは非同期）
5. デバッグログが必要な場合は「デバッグログを書き出す」を有効化
6. 出力形式は`.mp4`

※プラグインの設定は YMM4 の設定フォルダに自動保存され、次回起動時やコマンドライン出力（`--encode`）時にも引き継がれます。

## 高速モード（v2.0 新機能）

v2.0 から、NVENC の非同期ハードウェアエンコードに加えて **並列描画・静止フレームスキップ** を組み合わせた「高速モード」を搭載しました。H.264 / H.265 (HEVC) / AV1 および NVEncC コマンドライン指定モードのすべてで利用できます。

- **高速モード（並列描画）を使用する**（デフォルト: ON）
  - 複数ワーカー＋マルチセッション並列 NVENC（最大 8 セッション）により、Dual / Triple / Quad NVENC 搭載 GPU をフル活用して並列描画・並列エンコードします。
  - GPU ドライバの同時セッション上限に達した場合は自動でセッション数を調整し、非対応条件（`--lookahead` 指定時など）では単一セッション並列描画へ自動フォールバックします。
  - 他社製プラグインを含む区間は安全のため自動で単一ワーカーに分離して描画します。
  - オフにすると、従来の YMM4 標準描画方式で出力します。また、エラー発生時も自動で従来方式へフォールバックします。
- **静止フレームの描画をスキップする**（デフォルト: ON）
  - 前フレームと変化がないフレームの描画と GPU コピーを省略し、直前フレームを再利用して高速化します（標準出力と画質完全一致）。
- **アイテム描画キャッシュを使用する**（デフォルト: OFF）
  - 動画素材の上に静止した字幕・立ち絵・重いエフェクトが多く乗る場合に、アイテム単位の描画結果を再利用してさらに高速化します。
  - 仕組み上、標準出力と ±1 ピクセル程度のわずかな描画差が出る場合があるため、完全一致を重視する場合はオフのままご使用ください。

### 書き出し速度の比較目安

1920×1080 60fps・10分間（36,000フレーム）のプロジェクトでの実測例です（環境: Ryzen 9 5900X / RTX 5070 Ti / H.264 / アイテム描画キャッシュ ON）。

| プロジェクト負荷 | YMM4 標準出力<br>(MediaFoundation) | NVENC プラグイン<br>v1.0 | NVENC プラグイン<br>**v2.0（高速モード）** | 標準出力比 |
|---|---:|---:|---:|---:|
| **軽め**（動画 1 本＋縁取り・影付き字幕） | 1分54秒 | 1分30秒 | **35秒** | **約 3.3 倍** |
| **重め**（全編にレンズぼかし等・GPU 描画負荷大） | 4分13秒 | 4分4秒 | **3分13秒** | **約 1.3 倍（1分短縮）** |

※ GPU（特に NVENC 搭載基数）・CPU・エフェクトの重さ・他社製プラグインの有無などにより速度は大きく変動します。  
※ 静止画＋字幕中心の解説動画など、変化のないフレームが多いプロジェクトでは「静止フレームスキップ」によりさらに高速化されます。

## 上級者向け: NVEncC コマンドライン指定モード

出力設定の「上級者向け: NVEncC コマンドライン指定モード」を有効にすると、NVEncC と同じ形式のエンコーダーオプションを直接指定できます。モードを無効にしている間は従来の設定と処理経路がそのまま使われ、入力済みの通常設定とコマンドラインも互いに消去されません。

例:

```
--codec hevc --preset p7 --vbr 12000 --max-bitrate 18000 --lookahead 16 --aq --aq-temporal
```

対応オプション:

- **基本 / コーデック**: `-c`, `--codec` (`h264`, `hevc`, `av1`)
- **プリセット / チューン**: `-u`, `--preset` (`p1`～`p7`, `performance`, `default`, `quality`), `--tune` (`hq`, `uhq`, `ll`, `ull`, `lossless`)
- **レート制御 / 品質**: `--cbr`, `--vbr`, `--cbrhq`, `--vbrhq`, `--qvbr`, `--vbr-quality`, `--cqp`, `--lossless`
- **ビットレート / QP / VBV**: `--max-bitrate`, `--vbv-bufsize`, `--vbv-init`, `--qp-min`, `--qp-max`, `--qp-init`, `--chroma-qp-offset`
- **GOP / フレーム構造**: `--gop-len`, `-b`, `--bframes`, `--bref-mode`, `--ref`, `--strict-gop`, `--nonrefp`, `--lookahead`, `--lookahead-level`, `--tf-level`, `--weightp`, `--mv-precision`
- **AQ / マルチパス**: `--aq`, `--no-aq`, `--aq-temporal`, `--no-aq-temporal`, `--aq-strength`, `--multipass` (`none`, `2pass-quarter`, `2pass-full`)
- **プロファイル / レベル / 深度 / 形式**: `--output-depth` (`8`, `10`), `--output-csp` (`yuv420`, `yuv444`), `--profile`, `--level`, `--tier`, `--cabac`, `--cavlc`, `--deblock`, `--no-deblock`, `--aud`, `--pic-struct`, `--repeat-headers`, `--bluray`, `--cu-min`, `--cu-max`, `--part-size-min`, `--part-size-max`, `--tiles`, `--sar`
- **HDR10 / 色空間 / コンテナ**: `--colorrange`, `--colorprim`, `--transfer`, `--colormatrix`, `--videoformat`, `--chromaloc`, `--master-display`, `--max-cll`, `--video-tag`
- **HDR 変換 VPP**: `--vpp-ngx-truehdr`（`contrast`, `saturation`, `middlegray`, `maxluminance` 指定対応。D3D11 GPU シェーダーにより SDR→10bit HDR10 PQ/BT.2020 変換を実行）
- **音声**: `--audio-codec` (`aac`, `none`), `--audio-bitrate`（Windows Media Foundation AAC エンコーダの上限を超える値は対応最大値へ自動フォールバック）
- **互換オプション**: `--avhw` / `--avsw` など YMM4 からの GPU 入力では不要なデコーダー系オプションはエラーにせず無視します

指定を省略した項目には通常画面の設定値が使われます。YMM4 が入出力ファイルを管理するため、`-i` / `--input` / `-o` / `--output` は指定できません。未対応・重複・範囲外の指定は、エンコード開始時にエラーとして報告します。

## GPUの選択について
このプラグインは、YMM4本体が使用するGPUをそのまま利用します。  
そのため、YMM4が内蔵GPUなど、NVIDIA以外のGPUで動作している場合このプラグインは正常に動作しません。

以下のようなエラーが出る場合は、YMM4が内蔵GPU側で動作している可能性が高いです。  
- `nvEncOpenEncodeSessionEx failed (1)`  

Windowsの「グラフィック設定」で `YukkuriMovieMaker.exe` を  
**高パフォーマンスGPU（NVIDIA）に固定**してから、再度お試しください。  
手順は公式FAQをご参照ください。  
公式FAQ: https://manjubox.net/ymm4/faq/startup_trouble/select_gpu/


## 必要環境
- Windows 11
- YukkuriMovieMaker4 v4.58.0.0 以降（.NET 11 対応版）
- NVIDIA GPU と最新ドライバ
- ソースコードからビルドする場合: .NET 11 SDK / Visual Studio 2022（C++ デスクトップ開発）

AMD GPUやIntel GPUでは動作しません

AV1 出力を利用するには、AV1 の NVENC エンコードに対応した NVIDIA GPU が必要です。

## 音声
- AAC固定（Media FoundationのAACエンコーダを使用）

## デバッグログ
- デフォルトでは出力されません
- 「デバッグログを書き出す」を有効にすると、出力ファイルと同じ場所に `.nvenc_log.txt` が生成されます

## 配布用パッケージ
プラグインフォルダをzipで圧縮し、拡張子を`.ymme`に変更するとワンクリックインストールが可能です。

## ライセンス
MIT License

## 免責事項
本プラグインの利用は自己責任でお願いします。利用によって生じたいかなる損害についても作者は責任を負いません。

## 第三者ライセンス/依存関係
- NVIDIA NVENC SDK を使用します（SDK 自体は同梱しません。入手と利用は NVIDIA の EULA に従ってください）
- YukkuriMovieMaker v4 本体は同梱しません（本体の配布・利用は YMM4 の規約に従ってください）
- その他の第三者ライセンス表記については `THIRD_PARTY_NOTICES.txt` を参照してください

## 謝辞
- 並列描画・静止フレームスキップ・アイテム描画キャッシュの手法において、[YMM4-FastVideoEncoder](https://github.com/namakemono-san/YMM4-FastVideoEncoder)（MIT License）を参考にしています。

## 作者
たるたる [@tarutaru247](https://x.com/tarutaru247)
