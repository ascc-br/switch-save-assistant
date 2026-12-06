# NxEmu ⇄ Folder — operação e segurança

## Fluxo

1. Feche o emulador antes de comparar. Selecione a raiz de dados do NxEmu e o Folder.
2. Identifique jogo e jogador lógico; resolva associações e conflitos antes de transferir. Apenas pares pessoais existentes e elegíveis (`account` e `Legado`) admitem escrita.
3. Clique em Sincronizar, escolha a direção e confira a prévia. Datas não provam maior progresso. Não há mesclagem de arquivos.
4. Encerre completamente Dropbox, demais clientes de nuvem, outros emuladores e instâncias do SSA. Impeça outras gravações. Mantenha backup independente.
5. Confira origem, destino, backup e pasta pai da área de recuperação. Confirme somente se a origem contém a versão desejada. O cancelamento é possível antes da troca.
6. Confira resultado, central de backups e comparação atualizada. Em caso de falha ou recuperação pendente, não reabra o emulador nem retome a nuvem. Preserve os artefatos e investigue antes de repetir.

## Segurança e limites

- O motor revalida identidades, caminhos e manifestos, prepara backup e mantém diário de transação. O destino ativo é substituído integralmente; o original é preservado na área de recuperação.
- O bloqueio de processos é cooperativo, não uma sandbox nem uma garantia de exclusividade contra qualquer processo externo.
- A central NxEmu permite consulta e abertura das pastas, não restauração. Não reutilize procedimentos de restauração do Eden no NxEmu.
- A área `.ssa-nxemu-transaction-*` fica ao lado da raiz de destino, no mesmo volume, para permitir a troca e a recuperação. Pode estar dentro da raiz mais ampla do Dropbox ou outro serviço de nuvem. O backup independente não é essa área. Confira a pasta pai informada na confirmação e a área exibida no resultado. Planeje as exclusões no cliente de nuvem quando aplicáveis; se não puder aceitar a eventual sincronização desses dados, não execute a transferência. Não mova ou exclua áreas automaticamente: os diários contêm caminhos necessários à recuperação.
- O SSA não cria automaticamente pares ausentes, não mescla saves, não sincroniza automaticamente e não oferece restauração NxEmu pela interface.
- Para usar apenas a simulação do NxEmu, execute `SwitchSaveAssistant.exe --nxemu-read-only`. O parâmetro anterior `--nxemu-real-sync` continua aceito. Os laboratórios isolados continuam disponíveis para desenvolvimento.

## Homologação

A baseline 15K.5 (6090838) passou 614 testes no Windows. Ambas as direções foram homologadas no catálogo com cópias descartáveis (11/40 arquivos), incluindo verificação de conteúdo, backup e original retido. Os 309 arquivos protegidos permaneceram íntegros. A abertura e gravação do clone A foram observadas; a auditoria do clone B não demonstrou alteração no save. Isso não comprova gravação funcional nesse clone. A homologação não equivale a compatibilidade universal com todos os jogos, versões ou sistemas de arquivos.
