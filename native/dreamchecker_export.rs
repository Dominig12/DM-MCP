// SPDX-License-Identifier: GPL-3.0-or-later
//! DM-MCP adapter, compiled inside the pinned DreamChecker crate.
//! Move existing analysis facts out of the normal diagnostic pass; do not
//! run another AST traversal or claim complete runtime call/effect coverage.
use super::*;

#[derive(Clone, Copy)]
pub struct CallFact<'o> {
    pub target: ProcRef<'o>,
    pub location: Location,
    pub new_context: bool,
    pub receiver: TypeRef<'o>,
    pub is_exact: bool,
    pub inherit_receiver: bool,
}

pub struct Facts<'o> {
    calls: HashMap<ProcRef<'o>, Vec<CallEdge<'o>>>,
    return_types: HashMap<ProcRef<'o>, TypeExpr<'o>>,
    sleeping: ViolatingProcs<'o>,
    impure: ViolatingProcs<'o>,
    waitfor_disabled: HashSet<ProcRef<'o>>,
}

pub fn analyze<'o>(context: &'o Context, tree: &'o ObjectTree) -> Facts<'o> {
    let analysis = run_inner(context, tree, false);
    Facts {
        calls: analysis.call_tree,
        return_types: analysis.return_type,
        sleeping: analysis.sleeping_procs,
        impure: analysis.impure_procs,
        waitfor_disabled: analysis.waitfor_procs,
    }
}

impl<'o> Facts<'o> {
    pub fn call_count(&self, proc: ProcRef<'o>) -> usize {
        self.calls.get(&proc).map_or(0, Vec::len)
    }

    pub fn calls(&self, proc: ProcRef<'o>) -> impl Iterator<Item = CallFact<'o>> + '_ {
        self.calls.get(&proc).into_iter().flatten().map(Self::call_fact)
    }

    pub fn call_at(&self, proc: ProcRef<'o>, ordinal: usize) -> Option<CallFact<'o>> {
        self.calls.get(&proc)?.get(ordinal).map(Self::call_fact)
    }

    fn call_fact(edge: &CallEdge<'o>) -> CallFact<'o> {
        CallFact {
            target: edge.proc,
            location: edge.location,
            new_context: edge.new_context,
            receiver: edge.src,
            is_exact: edge.is_exact,
            inherit_receiver: edge.inherit_receiver,
        }
    }

    // These are DreamChecker annotation/type-expression entries, NOT
    // inferred runtime return types or complete value dependency summaries.
    pub fn return_type(&self, proc: ProcRef<'o>) -> Option<(&'static str, Option<String>)> {
        self.return_types.get(&proc).map(|value| match value {
            TypeExpr::Static(StaticType::Type(ty)) =>
                ("static_annotation", Some(ty.path.clone())),
            TypeExpr::Static(StaticType::List { list, .. }) =>
                ("list_annotation", Some(list.path.clone())),
            TypeExpr::Static(StaticType::None) => ("unknown_static", None),
            TypeExpr::Static(StaticType::Proc) => ("proc_annotation", None),
            TypeExpr::ParamTypepath { .. } => ("parameter_typepath_expression", None),
            TypeExpr::ParamStaticType { .. } => ("parameter_static_type_expression", None),
            TypeExpr::Condition { .. } => ("conditional_type_expression", None),
        })
    }

    pub fn sleep_evidence(&self, proc: ProcRef<'o>) -> &[(String, Location)] {
        self.sleeping.get_violators(proc).map_or(&[], Vec::as_slice)
    }

    pub fn impurity_evidence(&self, proc: ProcRef<'o>) -> &[(String, Location)] {
        self.impure.get_violators(proc).map_or(&[], Vec::as_slice)
    }

    pub fn waitfor_disabled(&self, proc: ProcRef<'o>) -> bool {
        self.waitfor_disabled.contains(&proc)
    }
}
