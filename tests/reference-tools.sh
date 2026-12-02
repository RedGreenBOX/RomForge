#!/usr/bin/env bash
set -euo pipefail
kind="$1"
root="$(realpath "$2")"
project=tests/RomForge.Smoke/RomForge.Smoke.csproj
dotnet run --project "$project" -c Release --no-build -- --reference-fixtures "$root"
case "$kind" in
  ext4)
    for image in native-ext4 native-ext4-checksums; do
      e2fsck -fn "$root/$image.img"
      for name in repeat mixed small empty; do
        debugfs -R "dump /$name $root/$image-$name" "$root/$image.img"
        cmp "$root/source/$name" "$root/$image-$name"
      done
    done
    mke2fs -q -t ext2 -O none -b 4096 -I 256 -d "$root/source" "$root/reference-ext4.img" 4096
    ;;
  erofs)
    for image in native-erofs native-erofs-lz4; do
      fsck.erofs --extract="$root/$image-extracted" "$root/$image.img"
      for name in repeat mixed small empty; do
        cmp "$root/source/$name" "$root/$image-extracted/$name"
      done
    done
    mkfs.erofs "$root/reference-erofs.img" "$root/source"
    ;;
  sparse|super|avb)
    # Only synthetic fixtures are exposed to the disposable container.
    docker run --rm -v "$root:/fixtures" -w /fixtures archlinux:base bash -euc '
      pacman -Syu --noconfirm --needed android-tools python openssl diffutils
      pacman -Q android-tools diffutils
      command -v cmp
      case "$1" in
        sparse)
          simg2img native-sparse.img android-expanded.img
          cmp sparse-raw.img android-expanded.img
          img2simg sparse-raw.img reference-sparse.img
          ;;
        super)
          lpdump native-super.img
          mkdir unpacked
          lpunpack -p system_a native-super.img unpacked
          cmp partition.img unpacked/system_a.img
          if cmp -s original-partition.img unpacked/system_a.img; then
            echo "Super replacement did not change partition bytes" >&2
            exit 1
          fi
          lpmake --metadata-size 4096 --metadata-slots 2 --device-size 8388608 --group main:8192 --partition system_a:readonly:4096:main --image system_a=partition.img --output reference-super.img
          ;;
        avb)
          umask 077
          openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out ephemeral.pem
          trap "rm -f ephemeral.pem" EXIT
          cp avb-raw.img system.img
          avbtool add_hash_footer --image system.img --partition_name system --partition_size 131072 --algorithm SHA256_RSA2048 --key ephemeral.pem --output_vbmeta_image reference-vbmeta.img
          avbtool verify_image --image system.img --key ephemeral.pem
          avbtool extract_public_key --key ephemeral.pem --output avb-public.bin
          chmod 644 reference-vbmeta.img avb-public.bin
          ;;
      esac
    ' reference-tools "$kind"
    ;;
  *) echo "Unknown reference check: $kind" >&2; exit 2 ;;
esac
dotnet run --project "$project" -c Release --no-build -- --reference-read "$kind" "$root"
